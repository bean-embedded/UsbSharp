using System.Threading.Channels;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

internal static class CanLoopbackStream
{
    internal const int TxSize = 72, RxSize = 80;
    private const uint TestId = 0x123;
    private static ReadOnlySpan<byte> DlcLengths => [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64];

    internal static void Encode(Span<byte> frame, uint cookie, int sequence)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(frame, TestId);
        frame[4] = 0xF3; // DLC 15，CAN FD + BRS。
        frame.Slice(5, 3).Clear(); // CAN0，echo_id=0。
        BinaryPrimitives.WriteUInt32LittleEndian(frame[8..], cookie);
        BinaryPrimitives.WriteInt32LittleEndian(frame[12..], sequence);
        frame.Slice(16, 56).Fill((byte)(sequence ^ 0xA5));
    }

    internal sealed class Receiver(uint cookie, int capacity)
    {
        private readonly byte[] _seen = new byte[(capacity + 7) / 8];
        private long[]? _frameStarts, _frameTicks;
        private long _frameDeadline;
        private int _frameSamples;

        internal void EnableFrameTiming(long deadline)
        {
            _frameStarts = new long[4096];
            _frameTicks = new long[4096];
            _frameDeadline = deadline;
        }

        internal void MarkWrite(int first, int count)
        {
            if (_frameStarts is null || first >= _frameStarts.Length) return;
            long now = Stopwatch.GetTimestamp();
            Array.Fill(_frameStarts, now, first, Math.Min(count, _frameStarts.Length - first));
        }

        internal void ReportFrameTiming()
        {
            if (_frameTicks is null) return;
            if (_frameSamples == 0) throw new InvalidDataException("没有完整的单帧时延样本。");
            Array.Sort(_frameTicks, 0, _frameSamples);
            double Ms(double p) => _frameTicks[(int)Math.Ceiling(_frameSamples * p) - 1] * 1000.0 / Stopwatch.Frequency;
            Console.WriteLine("FrameLatency " + JsonSerializer.Serialize(new { Samples = _frameSamples, P50Ms = Ms(.5), P99Ms = Ms(.99) }));
        }

        internal int HighestSequence = -1;
        private readonly byte[] _tail = new byte[RxSize];
        internal int TailLength { get; private set; }
        internal int Frames { get; private set; }
        internal int Duplicates, Echoes;
        internal long WireBytes;

        internal void Accept(ReadOnlySpan<byte> data, int issued)
        {
            WireBytes += data.Length;
            while (!data.IsEmpty)
            {
                if (TailLength != 0 || data.Length < 16 || data.Length < RecordLength(data))
                {
                    int need = TailLength < 16 ? 16 - TailLength : RecordLength(_tail) - TailLength;
                    int copy = Math.Min(need, data.Length);
                    data[..copy].CopyTo(_tail.AsSpan(TailLength));
                    TailLength += copy;
                    data = data[copy..];
                    if (TailLength >= 16 && TailLength == RecordLength(_tail))
                    {
                        Record(_tail.AsSpan(0, TailLength), issued);
                        TailLength = 0;
                    }
                    continue;
                }
                int size = RecordLength(data);
                Record(data[..size], issued);
                data = data[size..];
            }
        }

        private static int RecordLength(ReadOnlySpan<byte> data) => (data[13] & 2) != 0 ? 16 : 16 + DlcLengths[data[13] >> 4];

        private void Record(ReadOnlySpan<byte> data, int issued)
        {
            byte flags = data[13];
            bool echo = (flags & 2) != 0;
            int length = data.Length;
            if (echo) Echoes++;
            else if (length == RxSize && (flags & 5) == 5 && data[12] == 0 &&
                (BinaryPrimitives.ReadUInt32LittleEndian(data) & ~0x20000000u) == TestId &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) == cookie)
            {
                int seq = BinaryPrimitives.ReadInt32LittleEndian(data[20..]);
                if ((uint)seq >= (uint)issued || seq >= capacity || BinaryPrimitives.ReadUInt16LittleEndian(data[14..]) != ushort.MaxValue ||
                    data.Slice(24, 56).ContainsAnyExcept((byte)(seq ^ 0xA5)))
                    throw new InvalidDataException("回环 RX 的序号、echo_id 或载荷不匹配。");
                byte mask = (byte)(1 << (seq & 7));
                ref byte bits = ref _seen[seq >> 3];
                if ((bits & mask) != 0) Duplicates++;
                else
                {
                    bits |= mask;
                    Frames++;
                    if (_frameStarts is not null && seq < _frameStarts.Length && _frameStarts[seq] > 0)
                    {
                        long now = Stopwatch.GetTimestamp();
                        if (now < _frameDeadline) _frameTicks![_frameSamples++] = now - _frameStarts[seq];
                    }
                }
                HighestSequence = Math.Max(HighestSequence, seq);
            }
        }
    }

    internal static async Task<CanRun> MeasureAsync(CanLoopback.BulkTransfer bulk, string backend, bool rawIo,
        CanCredits credit, int seconds, int window, CanWorkload workload, CancellationToken token, CanPipeWorkers? workers = null, StopTimeline? timeline = null, int readDepth = 1, ReusableReadSession? session = null, bool notifyOnce = false, TaskSessionAdapter? taskSession = null, Func<long>? readAlternateQueries = null, bool wakeScanOnCancellation = false)
    {
        if (readDepth is not (1 or 4) || (workers is { Session: null } && readDepth != 1))
            throw new ArgumentOutOfRangeException(nameof(readDepth));
        if (notifyOnce && (workers is not null || session is not null || readDepth != 4))
            throw new ArgumentException("完成通知实验使用深度 4 的普通异步读写。");
        var threadProbe = taskSession?.FixedConsumer?.Probe;
        var perTaskSignal = notifyOnce ? new CompletionSignal() : null;
        var signal = taskSession?.ScanSignal ?? perTaskSignal;
        var probe = taskSession is not null && Environment.GetEnvironmentVariable("USBSHARP_RESUME_PROBE") == "1"
            ? new ConsumerResumeProbe() : null;
        const int blockBytes = 4096;
        var inBuffers = new byte[readDepth][];
        var reads = new CanPending[readDepth];
        var submitted = new long[readDepth];
        if (session is null) for (int i = 0; i < readDepth; i++) inBuffers[i] = workers?.Session?.Buffer(2, i) ?? taskSession?.Buffer(0x81, i) ?? new byte[blockBytes];
        var operations = session is null ? null : new ReusableReadSession.Operation?[readDepth];
        // 一个协调循环独占此数组。非队首成功后留在原槽，失败则立即唤醒循环。
        var waitSet = readDepth > 1 && signal is null && workers is null ? new Task[readDepth + 3] : null;
        int head = 0;
        byte[] outBuffer = workers?.Session?.Buffer(1, 0) ?? taskSession?.Buffer(0x01) ?? new byte[7 * TxSize], statusBuffer = workers?.Session?.Buffer(0, 0) ?? taskSession?.Buffer(0x83) ?? new byte[512];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var stopOwner = taskSession is null ? default : stop.Token.UnsafeRegister(static o => ((TaskSessionAdapter)o!).Stop(), taskSession);
        using var cancelSession = session is null ? default : stop.Token.UnsafeRegister(static value => ((ReusableReadSession)value!).CancelPending(), session);
        // 协调循环按提交顺序消费数据 IN，短读可能只包含一条 CAN 记录的片段。
        using var wakeOnCancel = workers is null ? default : token.UnsafeRegister(static w => ((CanPipeWorkers)w!).Wake(), workers);
        CanPending update = default, write = default;
        int issued = 0, confirmed = 0, batch = 0;
        int capacity = checked((seconds + 4) * 16384); // 与 C 基准相同，窗口内不扩容。
        var receiver = new Receiver(credit.Session, capacity);
        long inWindow = 0;
        long drainStarted = 0, allocated = 0;
        double cpuMilliseconds = 0, elapsedSeconds = 0;
        var latency = new List<long>(4096);
        using var process = Process.GetCurrentProcess();
        int framesInWindow = 0, txInWindow = 0, windowTransfers = 0;
        bool stopping = false;
        CanCredits.Stats before = default;
        var errors = new CanCleanup();
        try
        {
            for (int i = 0; i < readDepth; i++) SubmitRead(i);
            update = Submit(0x83, statusBuffer);
            async Task NextReport(int? expectedTx = null)
            {
                int previous = credit.Reports;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                while (true)
                {
                    int count;
                    try
                    {
                        if (signal is not null)
                        {
                            while (!update.IsCompleted)
                            {
                                CheckReadFailures();
                                await signal.WaitAsync(timeout.Token);
                            }
                            CheckReadFailures();
                            count = update.GetResult();
                        }
                        else
                        {
                            var report = update.WaitAsync(timeout.Token);
                            if (waitSet is not null)
                            {
                                while (!report.IsCompleted) await WaitForReadOrControl(report, includeHead: false);
                                CheckReadFailures();
                            }
                            count = await report;
                        }
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == timeout.Token &&
                        timeout.IsCancellationRequested && !token.IsCancellationRequested)
                    { throw new TimeoutException("等待周期统计超时。"); }
                    if (count > 0) credit.Accept(statusBuffer.AsSpan(0, count));
                    taskSession?.Return(0x83, 0, update);
                    update = Submit(0x83, statusBuffer);
                    if (credit.Reports == previous) continue;
                    if (!expectedTx.HasValue) return;
                    // 排空期间可能已有一个较早的快照等待消费。固件的最终计数或错误才结束等待。
                    var delta = credit.Counters.Since(before);
                    if (delta.TxDropped != 0 || delta.Failed != 0 || delta.RxDropped != 0 ||
                        delta.Completed >= expectedTx.Value && delta.Received >= expectedTx.Value) return;
                    previous = credit.Reports;
                }
            }
            await NextReport();
            before = credit.Counters;
            using var cancelWake = wakeScanOnCancellation ? signal!.WakeOnCancellation(token) : default;
            var scanToken = wakeScanOnCancellation ? CancellationToken.None : token;
#if USBSHARP_CPU_PROFILE
            JetBrains.Profiler.Api.MeasureProfiler.StartCollectingData();
#endif
            var counters = taskSession?.PollCounters;
            var pollStart = counters?.Snapshot() ?? default;
            long queriesBefore = readAlternateQueries?.Invoke() ?? 0;
            long allocationBaseline = GC.GetTotalAllocatedBytes(precise: true);
            var cpuBaseline = process.TotalProcessorTime;
            threadProbe?.Check();
            BenchmarkEvents.Log.WindowStart();
            long windowStart = Stopwatch.GetTimestamp();
            long windowEnd = windowStart + seconds * Stopwatch.Frequency;
            if (Environment.GetEnvironmentVariable("USBSHARP_FRAME_LATENCY") == "1") receiver.EnableFrameTiming(windowEnd);
            if (probe is not null) probe.Deadline = windowEnd;
            long wakeDeadline = windowEnd;
            var clock = Stopwatch.StartNew();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task alarm = Task.Delay(TimeSpan.FromSeconds(seconds), timer.Token);
            signal?.Watch(alarm);
            while (true)
            {
                threadProbe?.Check();
                if (readDepth > 1 && workers is null) CheckReadFailures();
                token.ThrowIfCancellationRequested();
                if (!stopping && clock.Elapsed.TotalSeconds >= seconds)
                {
                    if (timeline is not null) timeline.StopSending = Stopwatch.GetTimestamp();
                    elapsedSeconds = clock.Elapsed.TotalSeconds;
                    BenchmarkEvents.Log.WindowStop();
                    stopping = true;
                    inWindow = receiver.WireBytes;
                    framesInWindow = receiver.Frames;
                    txInWindow = confirmed;
                    allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationBaseline;
                    cpuMilliseconds = (process.TotalProcessorTime - cpuBaseline).TotalMilliseconds;
                    if (counters is not null)
                    {
                        var end = counters.Snapshot();
                        Console.WriteLine("WaitPolls=" + JsonSerializer.Serialize(new { Polls = end.Polls - pollStart.Polls,
                            Skipped = end.Skipped - pollStart.Skipped, Transfers = windowTransfers }));
                    }
                    probe?.Report(windowTransfers);
                    if (readAlternateQueries is not null)
                        Console.WriteLine($"AlternateQueries Before={queriesBefore} Window={readAlternateQueries() - queriesBefore}");
#if USBSHARP_CPU_PROFILE
                    JetBrains.Profiler.Api.MeasureProfiler.StopCollectingData();
#endif
                    alarm = Task.Delay(TimeSpan.FromSeconds(3), timer.Token);
                    signal?.Watch(alarm);
                    wakeDeadline = Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency;
                }
                if (stopping && (!write.Active && receiver.Frames == issued || alarm.IsCompleted)) break;
                if (reads[head].IsCompleted)
                {
                    var consumed = reads[head];
                    int n = reads[head].GetResult();
                    reads[head] = default;
                    long observed = Stopwatch.GetTimestamp();
                    if (observed < windowEnd) windowTransfers++;
                    if (submitted[head] >= windowStart && observed < windowEnd && n > 0 && latency.Count < latency.Capacity)
                        latency.Add(observed - submitted[head]);
                    if (operations is null) receiver.Accept(inBuffers[head].AsSpan(0, n), issued);
                    else
                    {
                        var completed = operations[head]!.Value;
                        receiver.Accept(completed.Data.Span, issued);
                        completed.Dispose();
                        operations[head] = null;
                    }
                    taskSession?.Return(0x81, head, consumed);
                    SubmitRead(head);
                    head = (head + 1) % readDepth;
                }
                if (update.IsCompleted)
                {
                    int n = update.GetResult();
                    if (Stopwatch.GetTimestamp() < windowEnd) windowTransfers++;
                    if (n > 0) credit.Accept(statusBuffer.AsSpan(0, n));
                    taskSession?.Return(0x83, 0, update);
                    update = Submit(0x83, statusBuffer);
                }
                if (write.Active && write.IsCompleted)
                {
                    if (write.GetResult() != batch * TxSize) throw new IOException("0x01 短写，本批发送状态不确定。");
                    if (Stopwatch.GetTimestamp() < windowEnd) windowTransfers++;
                    taskSession?.Return(0x01, 0, write);
                    confirmed += batch;
                    write = default;
                }
                if (!stopping && !write.Active && credit.Available > 0)
                {
                    // 第一帧单独确认外部回环正常，然后才开始持续下发。
                    int room = window - (issued - 1 - receiver.HighestSequence);
                    batch = issued == 0 ? 1 : Math.Min(room, Math.Min(7, credit.Available));
                    if (batch > 0 && (issued == 0 || receiver.Frames > 0))
                    {
                        if (issued > capacity - batch) throw new InvalidDataException("发送帧数超过校验位图容量。");
                        credit.Reserve(batch);
                        for (int i = 0; i < batch; i++) Encode(outBuffer.AsSpan(i * TxSize, TxSize), credit.Session, issued++);
                        receiver.MarkWrite(issued - batch, batch);
                        write = Submit(0x01, outBuffer.AsMemory(0, batch * TxSize));
                    }
                }
                if (stopping && !write.Active && receiver.Frames == issued) break;
                if (signal is not null)
                {
                    // 尚有可按序消费的结果时继续收割，给状态及 OUT 每轮同样的处理机会。
                    if (!reads[head].IsCompleted && !update.IsCompleted && !(write.Active && write.IsCompleted) && !alarm.IsCompleted)
                    {
                        if (wakeScanOnCancellation) token.ThrowIfCancellationRequested();
                        var wait = signal.WaitAsync(scanToken);
                        if (probe is null || stopping) await wait;
                        else
                        {
                            probe.RecordChannelRead(wait);
                            await probe.Observe(wait, windowTransfers);
                        }
                        if (wakeScanOnCancellation) token.ThrowIfCancellationRequested();
                    }
                }
                else if (workers is not null) workers.WaitForCompletion(wakeDeadline);
                else if (waitSet is not null)
                {
                    var wait = WaitForReadOrControl(update.Task!, includeHead: true, alarm, write.Task);
                    if (probe is null || stopping) await wait;
                    else await probe.Observe(new ValueTask<Task>(wait), windowTransfers);
                }
                else if (!write.Active) await Task.WhenAny(reads[head].Task!, update.Task!, alarm);
                else await Task.WhenAny(reads[head].Task!, update.Task!, write.Task!, alarm);
            }
            // 等 OUT 终态后再归还缓冲区。超时视为失败，不能将提交数直接当作发送成功数。
            if (write.Active) throw new TimeoutException("测量结束后 OUT 仍未完成。");
            threadProbe?.Report();
            if (timeline is not null) timeline.TailComplete = Stopwatch.GetTimestamp();
            timer.Cancel();
            await NextReport(confirmed);
        }
        catch (Exception error) { errors.Primary = error; throw; }
        finally
        {
            drainStarted = Stopwatch.GetTimestamp();
            if (timeline is not null) timeline.CancelStarted = drainStarted;
            await errors.TryAsync("取消在途传输", stop.CancelAsync);
            if (timeline is not null) timeline.StopNotified = Stopwatch.GetTimestamp();
            if (workers is not null)
            {
                await errors.TryAsync("中止同步管道", workers.AbortPendingAsync);
                if (timeline is not null) timeline.AbortReturned = Stopwatch.GetTimestamp();
            }
            foreach (var read in reads) await errors.DrainAsync("0x81", read.AsTask(), stop.Token);
            if (operations is not null)
                foreach (var operation in operations) operation?.Dispose();
            await errors.DrainAsync("0x83", update.AsTask(), stop.Token);
            await errors.DrainAsync("0x01", write.AsTask(), stop.Token);
            errors.ThrowIfFailed();
        }
        long drained = Stopwatch.GetTimestamp();
        if (timeline is not null) timeline.Drained = drained;
        double drainMilliseconds = Stopwatch.GetElapsedTime(drainStarted, drained).TotalMilliseconds;
        latency.Sort();
        double? Percentile(double p) => latency.Count == 0 ? null :
            latency[(int)Math.Ceiling(p * latency.Count) - 1] * 1000.0 / Stopwatch.Frequency;
        var result = new CanRun(backend, rawIo, seconds, window, workload, blockBytes, readDepth, outBuffer.Length / TxSize,
            credit.Counters.Since(before), confirmed, receiver.Frames, receiver.Duplicates, receiver.Echoes, receiver.TailLength,
            framesInWindow, elapsedSeconds, inWindow, (long)txInWindow * TxSize, latency.Count,
            latency.Count == 0 ? null : latency.Average() * 1000.0 / Stopwatch.Frequency,
            Percentile(.5), Percentile(.95), Percentile(.99), cpuMilliseconds, allocated, drainMilliseconds) { WindowTransfers = windowTransfers };
        result.CheckIntegrity();
        receiver.ReportFrameTiming();
        if (timeline is null) Console.WriteLine(JsonSerializer.Serialize(result));
#if USBSHARP_CPU_PROFILE
        JetBrains.Profiler.Api.MeasureProfiler.SaveData();
#endif
        return result;

        CanPending Submit(byte address, Memory<byte> buffer, int slot = 0)
        {
            if (workers is not null) return workers.Submit(address, buffer, stop.Token, slot);
            if (taskSession is not null) return taskSession.Submit(address, slot, buffer, stop.Token);
            var task = bulk(address, buffer, stop.Token);
            perTaskSignal?.Watch(task);
            return new CanPending(task);
        }

        void SubmitRead(int slot)
        {
            submitted[slot] = Stopwatch.GetTimestamp();
            if (session is null) reads[slot] = Submit(0x81, inBuffers[slot], slot);
            else
            {
                var operation = session.Submit(slot);
                operations![slot] = operation;
                reads[slot] = new CanPending(operation.Completion.AsTask());
            }
            if (readDepth > 1 && workers is null) reads[slot].ThrowIfFailed();
        }

        void CheckReadFailures()
        {
            foreach (var read in reads) read.ThrowIfFailed();
        }

        Task<Task> WaitForReadOrControl(Task control, bool includeHead, Task? alarm = null, Task? output = null)
        {
            int count = 0;
            for (int i = 0; i < reads.Length; i++)
            {
                Task<int> read = reads[i].Task!;
                reads[i].ThrowIfFailed();
                if (!read.IsCompletedSuccessfully || (i == head && includeHead)) waitSet![count++] = read;
            }
            waitSet![count++] = control;
            if (alarm is not null) waitSet[count++] = alarm;
            if (output is not null) waitSet[count++] = output;
            return Task.WhenAny(waitSet.AsSpan(0, count));
        }

    }
}

// 单消费者。容量为一的信号保留在检查就绪状态与开始等待之间到达的完成通知。
internal class CompletionSignal
{
    private readonly Channel<byte> _channel = Channel.CreateBounded<byte>(
        new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Action _wake;
    internal CompletionSignal() => _wake = Notify;
    internal virtual void Notify() => _channel.Writer.TryWrite(0);
    internal bool HasPending => _channel.Reader.TryPeek(out _);

    internal virtual void Watch(Task task)
    {
        var awaiter = task.ConfigureAwait(false).GetAwaiter();
        if (awaiter.IsCompleted) _wake();
        else awaiter.UnsafeOnCompleted(_wake);
    }

    internal CancellationTokenRegistration WakeOnCancellation(CancellationToken token) =>
        token.UnsafeRegister(static state => ((CompletionSignal)state!).Notify(), this);

    internal virtual ValueTask<byte> WaitAsync(CancellationToken token) => _channel.Reader.ReadAsync(token);
}

// 每次成功的 UsbSharp 回环使用独立的单调时间轴，直到设备释放后才发布完整结果。
internal sealed class StopTimeline
{
    internal long StopSending, TailComplete, CancelStarted, StopNotified, AbortReturned, Drained, CloseStarted, Closed;

    internal CanStopTiming GetTiming(bool workers)
    {
        static double Ms(long start, long end) => Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
        return new(Ms(StopSending, TailComplete), Ms(TailComplete, CancelStarted), Ms(CancelStarted, StopNotified),
            workers ? Ms(StopNotified, AbortReturned) : null, Ms(workers ? AbortReturned : StopNotified, Drained),
            Ms(Drained, CloseStarted), Ms(CloseStarted, Closed), Ms(StopSending, Closed));
    }
}
