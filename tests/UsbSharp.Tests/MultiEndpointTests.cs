using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Benchmarks;
using UsbSharp.Transfers;

internal static unsafe class MultiEndpointTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("多端点会话：同管道保持顺序，其他管道可先交付，缓冲区可复用", OrderedPipes),
        ("多端点会话：取消先作用于全部在途请求，再逐笔排空", CancelAndDrain),
        ("多端点会话：查询失败且等待令牌取消时，仍确认终态", QueryFailure),
        ("WaitAny：队列唤醒、超时不命中 USB，多槽同醒保持实际结果", () => WaitHitAndOtherSlots(false)),
        ("WaitAny：非终态后等下一次事件，旧序号不能命中新投递", () => WaitHitIncomplete(false)),
        ("下标等待：队列唤醒和多个端点同醒", () => WaitHitAndOtherSlots(true)),
        ("下标等待：未到终态继续等待，重投拒绝旧序号", () => WaitHitIncomplete(true)),
        ("下标等待：同一端点队首轮换，命中当前槽及提交序号", IndexedHeadRotation),
        ("Task 交付：消费后才能重投，旧任务不能归还新请求的缓冲区", () => TaskBufferLease(false)),
        ("扫描通知：检查就绪后先到的唯一信号可消费，旧 Task 不能归还新请求", () => TaskBufferLease(true)),
        ("Task 交付：关闭后各任务等待原生取消终态并在所有者线程排空", () => TaskDrain(false)),
        ("扫描通知：取消后等待全部原生终态", () => TaskDrain(true)),
        ("槽位凭据：唯一的完成早于等待，旧凭据不能读取或归还新一代", () => TaskBufferLease(true, true)),
        ("槽位凭据：取消后在原生终态前拒绝归还，终态后保留令牌", () => TaskDrain(true, true)),
        ("扫描等待：检查后唯一一次取消可唤醒消费者，原生请求继续排空", () => TaskDrain(true, true, cancelBetweenCheckAndWait: true)),
        ("扫描诊断：区分内联信号、已完成排队读取和仍挂起的读取", ChannelReadCounters),
        ("固定消费者：多次扫描合并为一次通知后仍能按序归还全部槽", FixedMergedCompletions),
        ("固定消费者：板卡静默时外部取消唤醒并等待原生终态", () => FixedIdleDrain(false)),
        ("固定消费者：板卡静默时统计超时唤醒并等待原生终态", () => FixedIdleDrain(true)),
        ("固定消费者：热循环在没有完成事件时也能取消排空", () => FixedIdleDrain(false, true)),
        ("固定消费者：热循环及尾部超时唤醒并等待未完成的写入", () => FixedIdleDrain(true, true)),
        ("槽位凭据：队首在途时交付后槽异常，下一代仍可成功", ReceiptFailure)
    ];

    private static MultiEndpointSession.Pipe Pipe(byte id, int depth) => new(
        new(new object(), 0, 0, 0, new WinUsbPipeInformation { PipeId = id, PipeType = UsbPipeType.Bulk }, null, 0), 32, depth);

    private static void OrderedPipes()
    {
        int releases = 0;
        using var wake = new AutoResetEvent(false);
        using var session = new MultiEndpointSession([Pipe(0x87, 2), Pipe(0x06, 1)],
            _ => (Submit, Query, Cancel, () => releases++), wake);
        var first = session.GetSlot(0, 0);
        var second = session.GetSlot(0, 1);
        var output = session.GetSlot(1, 0);
        Check.True(!ReferenceEquals(first.Buffer, second.Buffer));
        first.Submit(8, default);
        second.Submit(12, default);
        output.Submit(0, default);
        Check.Throws<InvalidOperationException>(() => first.Submit(4, default));
        second.Signal.Set();
        Check.True(!session.Wait(0));
        output.Signal.Set();
        Check.True(session.Wait(0));
        Check.Equal(0, output.Result());
        first.Signal.Set();
        Check.True(session.Wait(0));
        Check.Equal(0, first.Result());
        first.Submit(3, default);
        Check.True(session.Wait(0));
        Check.Equal(0, second.Result());
        first.Signal.Set();
        Check.Equal(0, first.Result());
        Check.Throws<InvalidOperationException>(() => first.Result());
        Check.True(!session.Wait(0));
        wake.Set(); Check.True(session.Wait(0));
        Check.Equal(4, releases);

        static bool Submit(byte* b, uint n, NativeOverlapped* ov) { Marshal.SetLastPInvokeError(997); return false; }
        static bool Query(NativeOverlapped* ov, out uint n) { n = 0; return true; }
        static bool Cancel(NativeOverlapped* ov) => Kernel32Native.SetEvent(ov->EventHandle & ~1);
    }

    private static void WaitHitAndOtherSlots(bool indexedWait)
    {
        int releases = 0;
        using var wake = new AutoResetEvent(false);
        using var session = new MultiEndpointSession([Pipe(0x81, 2), Pipe(0x01, 1)],
            pipe => (Submit, (NativeOverlapped* ov, out uint n) => { n = pipe.PipeId == 1 ? 3u : 2u; return true; },
                ov => Kernel32Native.SetEvent(ov->EventHandle & ~1), () => releases++), wake, indexedWait);
        var counters = new MultiEndpointSession.PollCounters();
        var reads = new[] { session.GetSlot(0, 0), session.GetSlot(0, 1), session.GetSlot(1, 0) };
        foreach (var slot in reads) slot.Submit(8, default);
        Check.Equal(default(MultiEndpointSession.WaitHit), session.WaitForSlot(0));
        wake.Set();
        var control = session.WaitForSlot(0);
        Check.Equal(default(MultiEndpointSession.WaitHit), control);
        foreach (var slot in reads) Check.True(!slot.CheckReady(control, counters) && slot.Pending);
        Check.Equal((3L, 0L), counters.Snapshot());
        foreach (var slot in reads) slot.Signal.Set();
        var hit = session.WaitForSlot(0);
        Check.True(ReferenceEquals(reads[0], hit.Slot));
        for (int i = 0; i < reads.Length; ++i)
        {
            Check.True(reads[i].CheckReady(hit, counters));
            Check.Equal(i == 2 ? 3 : 2, reads[i].Result());
        }
        Check.Equal((5L, 1L), counters.Snapshot());
        Check.Equal(3, releases);
        static bool Submit(byte* b, uint n, NativeOverlapped* ov) { Marshal.SetLastPInvokeError(997); return false; }
    }

    private static void WaitHitIncomplete(bool indexedWait)
    {
        int queries = 0, releases = 0;
        using var queried = new ManualResetEventSlim();
        using var session = new MultiEndpointSession([Pipe(0x81, 1)],
            _ => (Submit, Query, ov => Kernel32Native.SetEvent(ov->EventHandle & ~1), () => releases++), indexedWait: indexedWait);
        var slot = session.GetSlot(0, 0);
        slot.Submit(8, default);
        slot.Signal.Set();
        var hit = session.WaitForSlot(0);
        var counters = new MultiEndpointSession.PollCounters();
        Check.True(slot.CheckReady(hit, counters));
        // Run the single owner's blocking result query on a worker, inject only the second signal here.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = Task.Run(() => slot.Result(deadline.Token));
        try
        {
            Check.True(queried.Wait(TimeSpan.FromSeconds(3)));
            Check.True(!result.IsCompleted && Volatile.Read(ref releases) == 0);
        }
        finally { slot.Signal.Set(); }
        Check.Equal(6, result.GetAwaiter().GetResult());
        Check.Equal(2, queries);
        Check.Equal(1, releases);
        slot.Submit(8, default);
        Check.True(!slot.CheckReady(hit, counters));
        slot.Signal.Set();
        Check.True(slot.CheckReady(session.WaitForSlot(0), counters));
        Check.Equal(6, slot.Result());
        Check.Equal((1L, 2L), counters.Snapshot());
        Check.Equal(2, releases);

        static bool Submit(byte* b, uint n, NativeOverlapped* ov) { Marshal.SetLastPInvokeError(997); return false; }
        bool Query(NativeOverlapped* ov, out uint n)
        {
            if (++queries == 1) { n = 0; queried.Set(); Marshal.SetLastPInvokeError(996); return false; }
            n = 6; return true;
        }
    }

    private static void IndexedHeadRotation()
    {
        using var session = new MultiEndpointSession([Pipe(0x83, 1), Pipe(0x81, 2)],
            _ => (Submit, Query, ov => Kernel32Native.SetEvent(ov->EventHandle & ~1), () => { }), indexedWait: true);
        var first = session.GetSlot(1, 0);
        var next = session.GetSlot(1, 1);
        first.Submit(8, default);
        next.Submit(8, default);
        next.Signal.Set();
        Check.Equal(default(MultiEndpointSession.WaitHit), session.WaitForSlot(0));
        first.Signal.Set();
        var old = Consume(first);
        first.Submit(8, default);
        Check.True(!first.CheckReady(old, null));
        Consume(next);
        first.Signal.Set();
        var latest = Consume(first);
        Check.True(old.Sequence != latest.Sequence);

        MultiEndpointSession.WaitHit Consume(MultiEndpointSession.Slot expected)
        {
            var hit = session.WaitForSlot(0);
            Check.Equal(new MultiEndpointSession.WaitHit(expected, expected.Sequence), hit);
            Check.True(expected.CheckReady(hit, null));
            Check.Equal(8, expected.Result());
            return hit;
        }
        static bool Submit(byte* b, uint n, NativeOverlapped* ov) { Marshal.SetLastPInvokeError(997); return false; }
        static bool Query(NativeOverlapped* ov, out uint n) { n = 8; return true; }
    }

    private static void CancelAndDrain()
    {
        HashSet<nint> cancelled = [];
        HashSet<nint> submitted = [];
        int released = 0;
        var session = new MultiEndpointSession([Pipe(0x89, 3), Pipe(0x08, 2)], _ => (Submit, Query, Cancel, () => released++));
        for (int i = 0; i < 3; i++) session.GetSlot(0, i).Submit(32, default);
        for (int i = 0; i < 2; i++) session.GetSlot(1, i).Submit(16, default);
        session.Dispose(); session.Dispose();
        Check.Equal(5, released);
        Check.Throws<ObjectDisposedException>(() => session.GetSlot(0, 0).Submit(1, default));
        bool Submit(byte* b, uint n, NativeOverlapped* ov) { Check.True(submitted.Add((nint)ov)); Marshal.SetLastPInvokeError(997); return false; }
        bool Cancel(NativeOverlapped* ov) { Check.True(cancelled.Add((nint)ov)); return Kernel32Native.SetEvent(ov->EventHandle & ~1); }
        bool Query(NativeOverlapped* ov, out uint n) { Check.Equal(5, cancelled.Count); n = 0; Marshal.SetLastPInvokeError(995); return false; }
    }

    private static void TaskBufferLease(bool ownerNotify, bool reuseResults = false)
    {
        using var submitted = new AutoResetEvent(false);
        nint signal = 0;
        int owner = 0, releases = 0;
        using var adapter = new TaskSessionAdapter(1, wake =>
        {
            owner = Environment.CurrentManagedThreadId;
            return new MultiEndpointSession([Pipe(0x83, 1), Pipe(0x01, 1), Pipe(0x81, 1)],
                _ => (Submit, Query, Cancel, () => releases++), wake);
        }, notifyAfterScan: ownerNotify, reuseResults: reuseResults);
        var data = adapter.Buffer(0x81);
        var first = adapter.Submit(0x81, 0, data, default);
        Check.True(submitted.WaitOne(TimeSpan.FromSeconds(3)));
        Check.Throws<InvalidOperationException>(() => adapter.Return(0x81, 0, first));
        Check.True(!first.IsCompleted);
        Kernel32Native.SetEvent(signal);
        if (ownerNotify)
        {
            // 消费者已检查过 Task。等唯一的 USB 事件和扫描通知都发布后，才开始读通知。
            var notification = adapter.ScanSignal!;
            Check.True(SpinWait.SpinUntil(() => notification.HasPending, TimeSpan.FromSeconds(3)));
            Check.True(first.IsCompleted);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            notification.WaitAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            Check.True(!notification.HasPending);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        Check.Equal(2, first.WaitAsync(deadline.Token).GetAwaiter().GetResult());
        Check.Equal((byte)1, data[0]);
        Check.Throws<InvalidOperationException>(() => adapter.Submit(0x81, 0, data, default));
        adapter.Return(0x81, 0, first);
        var second = adapter.Submit(0x81, 0, data, default);
        Check.True(submitted.WaitOne(TimeSpan.FromSeconds(3)));
        Kernel32Native.SetEvent(signal);
        Check.Equal(2, second.WaitAsync(deadline.Token).GetAwaiter().GetResult());
        Check.Throws<InvalidOperationException>(() => adapter.Return(0x81, 0, first));
        if (reuseResults) Check.Throws<InvalidOperationException>(() => first.GetResult());
        adapter.Return(0x81, 0, second);
        Check.Equal(2, releases);

        bool Submit(byte* b, uint n, NativeOverlapped* ov)
        {
            Check.Equal(owner, Environment.CurrentManagedThreadId);
            b[0] = (byte)(releases + 1);
            signal = ov->EventHandle & ~1;
            submitted.Set();
            Marshal.SetLastPInvokeError(997);
            return false;
        }
        bool Query(NativeOverlapped* ov, out uint n) { Check.Equal(owner, Environment.CurrentManagedThreadId); n = 2; return true; }
        static bool Cancel(NativeOverlapped* ov) => Kernel32Native.SetEvent(ov->EventHandle & ~1);
    }

    private static void ReceiptFailure()
    {
        var injected = new IOException("第二笔提交失败");
        int submissions = 0;
        using var adapter = new TaskSessionAdapter(2, wake => new MultiEndpointSession(
            [Pipe(0x83, 1), Pipe(0x01, 1), Pipe(0x81, 2)],
            _ => (Submit, Query, ov => Kernel32Native.SetEvent(ov->EventHandle & ~1), () => { }), wake), reuseResults: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var head = adapter.Submit(0x81, 0, adapter.Buffer(0x81, 0), default);
        var buffer = adapter.Buffer(0x81, 1);
        var failed = adapter.Submit(0x81, 1, buffer, default);
        var error = Check.Throws<IOException>(() => failed.WaitAsync(deadline.Token).GetAwaiter().GetResult());
        Check.True(ReferenceEquals(injected, error));
        Check.True(ReferenceEquals(injected, Check.Throws<IOException>(failed.ThrowIfFailed)));
        Check.True(!head.IsCompleted);
        adapter.Return(0x81, 1, failed);
        var next = adapter.Submit(0x81, 1, buffer, default);
        Check.Equal(7, next.WaitAsync(deadline.Token).GetAwaiter().GetResult());
        adapter.Return(0x81, 1, next);

        bool Submit(byte* b, uint n, NativeOverlapped* ov)
        {
            switch (++submissions)
            {
                case 1: Marshal.SetLastPInvokeError(997); return false;
                case 2: throw injected;
                default: return true;
            }
        }
        static bool Query(NativeOverlapped* ov, out uint n) { n = 7; return true; }
    }

    private static void TaskDrain(bool ownerNotify, bool reuseResults = false, bool cancelBetweenCheckAndWait = false)
    {
        using var stop = new CancellationTokenSource();
        using var submitted = new CountdownEvent(3);
        using var cancelled = new CountdownEvent(3);
        var signals = new System.Collections.Concurrent.ConcurrentQueue<nint>();
        using var permitCompletion = new ManualResetEventSlim();
        int owner = 0, releases = 0;
        using var adapter = new TaskSessionAdapter(2, wake =>
        {
            owner = Environment.CurrentManagedThreadId;
            return new MultiEndpointSession([Pipe(0x83, 1), Pipe(0x01, 1), Pipe(0x81, 2)],
                _ => (Submit, Query, Cancel, () => releases++), wake);
        }, notifyAfterScan: ownerNotify, reuseResults: reuseResults);
        CanPending[] tasks = [adapter.Submit(0x81, 0, adapter.Buffer(0x81, 0), stop.Token),
            adapter.Submit(0x81, 1, adapter.Buffer(0x81, 1), stop.Token),
            adapter.Submit(0x83, 0, adapter.Buffer(0x83), stop.Token)];
        using var registration = stop.Token.Register(adapter.Stop);
        var scan = adapter.ScanSignal;
        using var cancelWake = cancelBetweenCheckAndWait ? scan!.WakeOnCancellation(stop.Token) : default;
        try
        {
            Check.True(submitted.Wait(TimeSpan.FromSeconds(3)));
            stop.Token.ThrowIfCancellationRequested();
            stop.Cancel();
            if (cancelBetweenCheckAndWait)
            {
                // 原生完成事件仍被扣住。取消是检查之后唯一可能唤醒此次读取的信号。
                var read = scan!.WaitAsync(CancellationToken.None);
                Check.True(read.IsCompletedSuccessfully);
                read.GetAwaiter().GetResult();
                var error = Check.Throws<OperationCanceledException>(stop.Token.ThrowIfCancellationRequested);
                Check.Equal(stop.Token, error.CancellationToken);
            }
            Check.True(cancelled.Wait(TimeSpan.FromSeconds(3)));
            Check.True(tasks.All(t => !t.IsCompleted));
            Check.Throws<InvalidOperationException>(() => adapter.Return(0x81, 0, tasks[0]));
        }
        finally
        {
            permitCompletion.Set();
            foreach (var signal in signals) Kernel32Native.SetEvent(signal);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        foreach (var task in tasks)
        {
            var error = Check.Throws<OperationCanceledException>(() => task.WaitAsync(deadline.Token).GetAwaiter().GetResult());
            Check.Equal(stop.Token, error.CancellationToken);
        }
        adapter.Return(0x81, 0, tasks[0]);
        adapter.Return(0x81, 1, tasks[1]);
        adapter.Return(0x83, 0, tasks[2]);
        Check.Equal(3, releases);

        bool Submit(byte* b, uint n, NativeOverlapped* ov)
        {
            Check.Equal(owner, Environment.CurrentManagedThreadId);
            signals.Enqueue(ov->EventHandle & ~1);
            submitted.Signal();
            Marshal.SetLastPInvokeError(997); return false;
        }
        bool Query(NativeOverlapped* ov, out uint n)
        {
            Check.Equal(owner, Environment.CurrentManagedThreadId);
            n = 0; Marshal.SetLastPInvokeError(995); return false;
        }
        bool Cancel(NativeOverlapped* ov)
        {
            Check.Equal(owner, Environment.CurrentManagedThreadId);
            cancelled.Signal();
            if (permitCompletion.IsSet) Kernel32Native.SetEvent(ov->EventHandle & ~1);
            return true;
        }
    }

    private static void FixedMergedCompletions()
    {
        using var submitted = new CountdownEvent(2);
        using var scanned = new AutoResetEvent(false);
        nint[] handles = new nint[2];
        int count = 0;
        using var adapter = new TaskSessionAdapter(2, wake => new MultiEndpointSession(
            [Pipe(0x83, 1), Pipe(0x01, 1), Pipe(0x81, 2)], _ => (Submit, Query,
            ov => Kernel32Native.SetEvent(ov->EventHandle & ~1), () => { }), wake), reuseResults: true, fixedConsumer: true);
        var reads = Enumerable.Range(0, 2).Select(i => adapter.Submit(0x81, i, adapter.Buffer(0x81, i), default)).ToArray();
        var limit = TimeSpan.FromSeconds(3);
        Check.True(submitted.Wait(limit));
        Check.True(reads.All(r => !r.IsCompleted));
        Check.Throws<InvalidOperationException>(() => adapter.Return(0x81, 0, reads[0]));
        // Each barrier submit runs only after the previous scan published its signal.
        for (int i = 0; i < reads.Length; i++)
        {
            Kernel32Native.SetEvent(handles[i]);
            Check.True(SpinWait.SpinUntil(() => reads[i].IsCompleted, limit));
            byte barrier = i == 0 ? (byte)0x01 : (byte)0x83;
            adapter.Submit(barrier, 0, adapter.Buffer(barrier), default);
            Check.True(scanned.WaitOne(limit));
        }
        Check.True(adapter.FixedConsumer!.TryWait(1000));
        Check.True(!adapter.FixedConsumer.TryWait(0));
        for (int i = 0; i < reads.Length; i++)
        {
            Check.Equal(i + 1, reads[i].GetResult());
            adapter.Return(0x81, i, reads[i]);
        }

        bool Submit(byte* b, uint n, NativeOverlapped* ov)
        {
            if (count < 2) { handles[count++] = ov->EventHandle & ~1; submitted.Signal(); }
            else scanned.Set();
            Marshal.SetLastPInvokeError(997); return false;
        }
        bool Query(NativeOverlapped* ov, out uint n) { n = (uint)(Array.IndexOf(handles, ov->EventHandle & ~1) + 1); return true; }
    }

    private static void FixedIdleDrain(bool timeout, bool inWindow = false)
    {
        int pending = inWindow ? 6 : 5;
        using var stop = new CancellationTokenSource();
        using var submitted = new CountdownEvent(pending);
        using var cancelled = new CountdownEvent(pending);
        using var permit = new ManualResetEventSlim();
        var handles = new System.Collections.Concurrent.ConcurrentQueue<nint>();
        int released = 0;
        nint firstReport = 0;
        bool reportSent = false;
        using var adapter = new TaskSessionAdapter(4, wake => new MultiEndpointSession(
            [Pipe(0x83, 1) with { Capacity = 512 }, Pipe(0x01, 1) with { Capacity = 504 }, Pipe(0x81, 4)], endpoint =>
            ((b, n, ov) => Submit(endpoint.PipeId, b, ov), Query, Cancel,
            () => Interlocked.Increment(ref released)), wake), reuseResults: true, fixedConsumer: true);
        byte[] sync = new byte[18];
        sync[0] = 123; sync[8] = sync[10] = sync[16] = 1;
        var run = adapter.FixedConsumer!.Run(() => CanLoopbackStream.MeasureAsync((_,_,_) => throw new InvalidOperationException(),
            "fixed-test", false, CanCredits.FromReply(sync, 123), inWindow && !timeout ? 30 : 1, 14, new("fake", 80_000_000, new string('0', 44)),
            stop.Token, readDepth: 4, taskSession: adapter, wakeScanOnCancellation: true));
        try
        {
            Check.True(submitted.Wait(TimeSpan.FromSeconds(3)), "在途请求没有全部进入原生层。");
            if (!timeout) stop.Cancel();
            Check.True(cancelled.Wait(TimeSpan.FromSeconds(7)));
            Check.True(!run.IsCompleted && Volatile.Read(ref released) == (inWindow ? 1 : 0));
        }
        finally
        {
            permit.Set();
            foreach (var handle in handles) Kernel32Native.SetEvent(handle);
        }
        void Finish() => run.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        if (timeout) Check.Equal(inWindow ? "测量结束后 OUT 仍未完成。" : "等待周期统计超时。", Check.Throws<TimeoutException>(Finish).Message);
        else Check.Throws<OperationCanceledException>(Finish);
        Check.Equal(pending + (inWindow ? 1 : 0), released);

        bool Submit(byte pipe, byte* b, NativeOverlapped* ov)
        {
            if (inWindow && pipe == 0x83 && !reportSent)
            {
                reportSent = true;
                firstReport = (nint)ov;
                var report = new Span<byte>(b, 48);
                report.Clear();
                report[0] = 0x44; report[1] = 0x43; report[2] = 2; report[3] = 1; report[4] = 48;
                report[6] = 123; report[10] = 1; report[14] = 2; report[16] = 30;
                return true;
            }
            handles.Enqueue(ov->EventHandle & ~1); submitted.Signal();
            Marshal.SetLastPInvokeError(997); return false;
        }
        bool Cancel(NativeOverlapped* ov)
        {
            cancelled.Signal();
            if (permit.IsSet) Kernel32Native.SetEvent(ov->EventHandle & ~1);
            return true;
        }
        bool Query(NativeOverlapped* ov, out uint n)
        {
            if ((nint)ov == firstReport) { firstReport = 0; n = 48; return true; }
            n = 0; Marshal.SetLastPInvokeError(995); return false;
        }
    }

    private static void ChannelReadCounters()
    {
        using var stop = new CancellationTokenSource();
        foreach (var token in new[] { stop.Token, CancellationToken.None })
        {
            var signal = new CompletionSignal();
            var probe = new ConsumerResumeProbe { Deadline = long.MaxValue };
            signal.Notify();
            var buffered = signal.WaitAsync(token);
            probe.RecordChannelRead(buffered);
            buffered.GetAwaiter().GetResult();

            var alreadySignaled = signal.WaitAsync(token);
            signal.Notify();
            Check.True(alreadySignaled.IsCompletedSuccessfully);
            probe.RecordChannelRead(alreadySignaled);
            alreadySignaled.GetAwaiter().GetResult();

            var pending = signal.WaitAsync(token);
            probe.RecordChannelRead(pending);
            signal.Notify();
            pending.GetAwaiter().GetResult();
            Check.Equal((3, 2, 1), probe.ChannelCounts);
        }
    }

    private static void QueryFailure()
    {
        using var stop = new CancellationTokenSource();
        var original = new IOException("第一次查询失败");
        int calls = 0, releases = 0;
        using var session = new MultiEndpointSession([Pipe(0x88, 1)], _ => ((b, n, ov) => true, Query, ov => true, () => releases++));
        var slot = session.GetSlot(0, 0);
        slot.Submit(12, default);
        Check.True(ReferenceEquals(original, Check.Throws<IOException>(() => slot.Result(stop.Token))));
        Check.Equal(1, releases);
        slot.Submit(12, default);
        Check.Equal(3, slot.Result()); Check.Equal(2, releases);
        bool Query(NativeOverlapped* ov, out uint n)
        {
            n = 3;
            if (++calls == 1) { stop.Cancel(); throw original; }
            if (calls == 2) { Marshal.SetLastPInvokeError(996); return false; }
            return true;
        }
    }
}
