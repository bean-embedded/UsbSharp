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
        ("Task 交付：消费后才能重投，旧任务不能归还新请求的缓冲区", () => TaskBufferLease(false)),
        ("扫描通知：检查就绪后先到的唯一信号可消费，旧 Task 不能归还新请求", () => TaskBufferLease(true)),
        ("Task 交付：关闭后各任务等待原生取消终态并在所有者线程排空", () => TaskDrain(false)),
        ("扫描通知：取消后等待全部原生终态", () => TaskDrain(true)),
        ("槽位凭据：唯一的完成早于等待，旧凭据不能读取或归还新一代", () => TaskBufferLease(true, true)),
        ("槽位凭据：取消后在原生终态前拒绝归还，终态后保留令牌", () => TaskDrain(true, true)),
        ("扫描等待：检查后唯一一次取消可唤醒消费者，原生请求继续排空", () => TaskDrain(true, true, cancelBetweenCheckAndWait: true)),
        ("扫描诊断：区分内联信号、已完成排队读取和仍挂起的读取", ChannelReadCounters),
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
