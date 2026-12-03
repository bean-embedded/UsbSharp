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

    internal sealed class Receiver(uint cookie)
    {
        private readonly HashSet<int> _seen = new();
        internal int HighestSequence = -1;
        private readonly byte[] _tail = new byte[RxSize];
        internal int TailLength { get; private set; }
        internal int Frames => _seen.Count;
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
                if ((uint)seq >= (uint)issued || BinaryPrimitives.ReadUInt16LittleEndian(data[14..]) != ushort.MaxValue ||
                    data.Slice(24, 56).ContainsAnyExcept((byte)(seq ^ 0xA5)))
                    throw new InvalidDataException("回环 RX 的序号、echo_id 或载荷不匹配。");
                if (!_seen.Add(seq)) Duplicates++;
                HighestSequence = Math.Max(HighestSequence, seq);
            }
        }
    }

    internal static async Task<CanRun> MeasureAsync(CanLoopback.BulkTransfer bulk, string backend, bool rawIo,
        CanCredits credit, int seconds, int window, CanWorkload workload, CancellationToken token)
    {
        byte[] outBuffer = new byte[7 * TxSize], inBuffer = new byte[4096], statusBuffer = new byte[512];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // 单个协调循环拥有计数、credit 及三个缓冲区。每条管道最多挂一笔 I/O。
        Task<int>? read = null, update = null, write = null;
        int issued = 0, confirmed = 0, batch = 0;
        var receiver = new Receiver(credit.Session);
        long inWindow = 0, rxStarted = 0;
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
            read = SubmitRead();
            update = bulk(0x83, statusBuffer, stop.Token);
            async Task NextReport(int? expectedTx = null)
            {
                int previous = credit.Reports;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                while (true)
                {
                    int count;
                    try { count = await update.WaitAsync(timeout.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { throw new TimeoutException("等待周期统计超时。"); }
                    if (count > 0) credit.Accept(statusBuffer.AsSpan(0, count));
                    update = bulk(0x83, statusBuffer, stop.Token);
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
#if USBSHARP_CPU_PROFILE
            JetBrains.Profiler.Api.MeasureProfiler.StartCollectingData();
#endif
            long allocationBaseline = GC.GetTotalAllocatedBytes(precise: true);
            var cpuBaseline = process.TotalProcessorTime;
            BenchmarkEvents.Log.WindowStart();
            long windowStart = Stopwatch.GetTimestamp();
            long windowEnd = windowStart + seconds * Stopwatch.Frequency;
            var clock = Stopwatch.StartNew();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task alarm = Task.Delay(TimeSpan.FromSeconds(seconds), timer.Token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!stopping && clock.Elapsed.TotalSeconds >= seconds)
                {
                    elapsedSeconds = clock.Elapsed.TotalSeconds;
                    BenchmarkEvents.Log.WindowStop();
                    stopping = true;
                    inWindow = receiver.WireBytes;
                    framesInWindow = receiver.Frames;
                    txInWindow = confirmed;
                    allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationBaseline;
                    cpuMilliseconds = (process.TotalProcessorTime - cpuBaseline).TotalMilliseconds;
#if USBSHARP_CPU_PROFILE
                    JetBrains.Profiler.Api.MeasureProfiler.StopCollectingData();
#endif
                    alarm = Task.Delay(TimeSpan.FromSeconds(3), timer.Token);
                }
                if (stopping && (write is null && receiver.Frames == issued || alarm.IsCompleted)) break;
                if (read.IsCompleted)
                {
                    int n = await read;
                    long observed = Stopwatch.GetTimestamp();
                    if (observed < windowEnd) windowTransfers++;
                    if (rxStarted >= windowStart && observed < windowEnd && n > 0 && latency.Count < latency.Capacity)
                        latency.Add(observed - rxStarted);
                    receiver.Accept(inBuffer.AsSpan(0, n), issued);
                    read = SubmitRead();
                }
                if (update.IsCompleted)
                {
                    int n = await update;
                    if (Stopwatch.GetTimestamp() < windowEnd) windowTransfers++;
                    if (n > 0) credit.Accept(statusBuffer.AsSpan(0, n));
                    update = bulk(0x83, statusBuffer, stop.Token);
                }
                if (write?.IsCompleted == true)
                {
                    if (await write != batch * TxSize) throw new IOException("0x01 短写，本批发送状态不确定。");
                    if (Stopwatch.GetTimestamp() < windowEnd) windowTransfers++;
                    confirmed += batch;
                    write = null;
                }
                if (!stopping && write is null && credit.Available > 0)
                {
                    // 第一帧单独确认外部回环正常，然后才开始持续下发。
                    int room = window - (issued - 1 - receiver.HighestSequence);
                    batch = issued == 0 ? 1 : Math.Min(room, Math.Min(7, credit.Available));
                    if (batch > 0 && (issued == 0 || receiver.Frames > 0))
                    {
                        credit.Reserve(batch);
                        for (int i = 0; i < batch; i++) Encode(outBuffer.AsSpan(i * TxSize, TxSize), credit.Session, issued++);
                        write = bulk(0x01, outBuffer.AsMemory(0, batch * TxSize), stop.Token);
                    }
                }
                if (stopping && write is null && receiver.Frames == issued) break;
                if (write is null) await Task.WhenAny(read, update, alarm);
                else await Task.WhenAny(read, update, write, alarm);
            }
            // 等 OUT 终态后再归还缓冲区。超时视为失败，不能将提交数直接当作发送成功数。
            if (write is not null) throw new TimeoutException("测量结束后 OUT 仍未完成。");
            timer.Cancel();
            await NextReport(confirmed);
        }
        catch (Exception error) { errors.Primary = error; throw; }
        finally
        {
            drainStarted = Stopwatch.GetTimestamp();
            await errors.TryAsync("取消在途传输", stop.CancelAsync);
            await errors.DrainAsync("0x81", read, stop.Token);
            await errors.DrainAsync("0x83", update, stop.Token);
            await errors.DrainAsync("0x01", write, stop.Token);
            errors.ThrowIfFailed();
        }
        double drainMilliseconds = Stopwatch.GetElapsedTime(drainStarted).TotalMilliseconds;
        latency.Sort();
        double? Percentile(double p) => latency.Count == 0 ? null :
            latency[(int)Math.Ceiling(p * latency.Count) - 1] * 1000.0 / Stopwatch.Frequency;
        var result = new CanRun(backend, rawIo, seconds, window, workload, inBuffer.Length, 1, outBuffer.Length / TxSize,
            credit.Counters.Since(before), confirmed, receiver.Frames, receiver.Duplicates, receiver.Echoes, receiver.TailLength,
            framesInWindow, elapsedSeconds, inWindow, (long)txInWindow * TxSize, latency.Count,
            latency.Count == 0 ? null : latency.Average() * 1000.0 / Stopwatch.Frequency,
            Percentile(.5), Percentile(.95), Percentile(.99), cpuMilliseconds, allocated, drainMilliseconds) { WindowTransfers = windowTransfers };
        Console.WriteLine(JsonSerializer.Serialize(result));
        result.CheckIntegrity();
#if USBSHARP_CPU_PROFILE
        JetBrains.Profiler.Api.MeasureProfiler.SaveData();
#endif
        return result;

        Task<int> SubmitRead()
        {
            rxStarted = Stopwatch.GetTimestamp();
            return bulk(0x81, inBuffer, stop.Token);
        }

    }
}
