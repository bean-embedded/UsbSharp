using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using Fake = PipeTransferTests.FakeTransfer;

internal static unsafe class PublicReaderTests
{
    internal static readonly (string Name, Action Run)[] Cases = [
        ("Reader: 已完成的旧领取可在新领取之后取结果", Unconsumed),
        ("Reader: 反序完成、归还与持块背压", Order), ("Reader: 领取取消不丢块，持块关闭设备", Cancellation),
        ("Reader: 查询异常无第二个事件也能排空", () => Fault(true)), ("Reader: 非队首故障及后续领取保留首次错误", () => Fault(false)),
        ("Reader: 推送中途失败并排空", PartialStart), ("Reader: 容量、端点、普通读取与维护互斥", Admission),
        ("Reader: 普通读已接纳时不能创建会话", OrdinaryWins), ("Reader: 取消和完成竞争只交付一次", CancelRace),
        ("Reader: 关闭自身错误与领取故障分离", CloseError)];

    private static T End<T>(Task<T> t) => t.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    private static void End(Task t) => t.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
    private static void Order()
    {
        using var io = new Driver();
        var r = io.Open(4);
        var first = r.ReadAsync().AsTask();
        for (int i = 3; i >= 1; i--) io.Finish(i, i == 3 ? 0u : 1u);
        Check.True(!first.IsCompleted);
        io.Finish(0);
        var a = End(first); var b = End(r.ReadAsync().AsTask()); var c = End(r.ReadAsync().AsTask()); var d = End(r.ReadAsync().AsTask());
        Check.Equal((byte)0, a.Data.Span[0]); Check.Equal((byte)1, b.Data.Span[0]); Check.Equal((byte)2, c.Data.Span[0]); Check.True(d.Data.IsEmpty);
        var fifth = r.ReadAsync().AsTask();
        Check.Throws<InvalidOperationException>(() => r.ReadAsync()); Check.Equal(4, io.Count);
        var old = b; b.Dispose(); a.Dispose(); Check.Equal(6, io.Count);
        io.Finish(5); io.Finish(4); var e = End(fifth); var f = End(r.ReadAsync().AsTask());
        old.Dispose(); Check.Throws<ObjectDisposedException>(() => _ = old.Data);
        Check.Equal((byte)4, e.Data.Span[0]); Check.Equal((byte)5, f.Data.Span[0]); Check.Equal(6, io.Count);
        End(r.DisposeAsync().AsTask()); c.Dispose(); d.Dispose(); e.Dispose(); f.Dispose();
        default(UsbReadBlock).Dispose(); Check.Throws<ObjectDisposedException>(() => _ = default(UsbReadBlock).Data);
    }
    private static void Unconsumed()
    {
        using var io = new Driver();
        var reader = io.Open(2);
        using var cancel = new CancellationTokenSource();
        var cancelled = reader.ReadAsync(cancel.Token);
        cancel.Cancel();
        var first = reader.ReadAsync();
        io.Finish(0);
        Check.True(SpinWait.SpinUntil(() => first.IsCompletedSuccessfully, 4000));
        var second = reader.ReadAsync();
        io.Finish(1);
        using var b = End(second.AsTask());
        using var a = first.GetAwaiter().GetResult();
        Check.Equal((byte)0, a.Data.Span[0]);
        Check.Equal((byte)1, b.Data.Span[0]);
        Check.Equal(cancel.Token, Check.Throws<OperationCanceledException>(() => cancelled.GetAwaiter().GetResult()).CancellationToken);
        End(reader.DisposeAsync().AsTask());
    }

    private static void Cancellation()
    {
        using var io = new Driver(); var r = io.Open(2);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Check.Equal(cts.Token, Check.Throws<OperationCanceledException>(() => End(r.ReadAsync(cts.Token).AsTask())).CancellationToken); Check.Equal(0, io.Count);
        using var next = new CancellationTokenSource(); var wait = r.ReadAsync(next.Token).AsTask(); next.Cancel();
        Check.Equal(next.Token, Check.Throws<OperationCanceledException>(() => End(wait)).CancellationToken);
        io.Finish(0); var held = End(r.ReadAsync().AsTask()); var pending = r.ReadAsync().AsTask();
        End(io.Fake.Device.DisposeAsync().AsTask()); Check.Throws<ObjectDisposedException>(() => End(pending));
        Check.Equal(1, io.Fake.FreeCalls); Check.Equal((byte)0, held.Data.Span[0]); held.Dispose(); Check.Equal(2, io.Count);
        Check.Throws<ObjectDisposedException>(() => End(r.ReadAsync().AsTask())); End(r.DisposeAsync().AsTask());
    }
    private static void Fault(bool query)
    {
        using var io = new Driver(); var r = io.Open(4); var wait = r.ReadAsync().AsTask();
        io.HoldOnCancel = 2;
        if (query) io.ThrowQuery = 2;
        io.Finish(2, error: query ? 996 : 31);
        Check.True(SpinWait.SpinUntil(() => Volatile.Read(ref io.CancelCalls) >= 3, 4000));
        if (query) { Check.True(!wait.IsCompleted); io.SetTerminalWithoutSignal(2); }
        var ex = Check.Throws<IOException>(() => End(wait));
        if (query) Check.True(ReferenceEquals(io.Injected, ex)); else { var native = (UsbException)ex; Check.Equal(31, native.NativeErrorCode); Check.Equal((byte?)0x81, native.PipeId); }
        Check.True(ReferenceEquals(ex, Check.Throws<IOException>(() => End(r.ReadAsync().AsTask()))));
        End(r.DisposeAsync().AsTask()); Check.Equal(4, io.Terminals);
    }
    private static void PartialStart()
    {
        using var io = new Driver { ThrowSubmit = 2 }; var r = io.Open(4);
        Check.True(ReferenceEquals(io.Injected, Check.Throws<IOException>(() => End(r.ReadAsync().AsTask()))));
        Check.Equal(2, io.Terminals); End(r.DisposeAsync().AsTask());
    }
    private static void Admission()
    {
        using var io = new Driver(); var f = io.Fake;
        foreach (int depth in new[] { 1, 2, 3, 4 }) End(io.Open(depth).DisposeAsync().AsTask());
        foreach (var (depth, size) in new[] { (0, 1), (5, 1), (1, 0), (4, 16 * 1024 * 1024 + 1), (4, int.MaxValue) })
            Check.Throws<ArgumentOutOfRangeException>(() => io.Open(depth, size));
        End(io.Open(4, 16 * 1024 * 1024).DisposeAsync().AsTask());
        Check.Throws<ArgumentNullException>(() => io.OpenAt(null!)); Check.Throws<ArgumentException>(() => io.OpenAt(f.Output));
        using var other = new Driver(); Check.Throws<ArgumentException>(() => io.OpenAt(other.Fake.Input));
        var r = io.Open(1); Check.Throws<InvalidOperationException>(() => io.Open(2)); Check.Throws<InvalidOperationException>(() => f.Read([]));
        Check.Throws<InvalidOperationException>(() => f.Device.TransferAsyncCore(f.Input, new byte[1], true, f.GetCurrent, io.Submit));
        Check.Throws<InvalidOperationException>(() => End(f.Device.MaintainPipeCore(f.Input, false, false, f.GetCurrent, (_, _) => true, (_, _) => true, (_, _) => true)));
        Check.Throws<InvalidOperationException>(() => End(f.Device.MaintainPipeCore(f.Input, true, false, f.GetCurrent, (_, _) => true, (_, _) => true, (_, _) => true)));
        Check.Throws<InvalidOperationException>(() => f.Device.SetPipeTimeoutCore(f.Input, 100, f.GetCurrent, (_, _, _, _, _) => true));
        Check.Throws<InvalidOperationException>(() => f.Device.SetBooleanPolicyCore(f.Input, UsbBooleanPipePolicy.RawIo, true, f.GetCurrent, (_, _, _, _, _) => true));
        Check.Throws<InvalidOperationException>(() => f.Device.ControlTransfer(1, 11, 0, 0, Span<byte>.Empty));
        Check.True(f.Write(f.Data) == f.Data.Length); End(r.DisposeAsync().AsTask()); Check.Equal(0, f.Read([]));
        f.ActiveSetting++; Check.Throws<InvalidOperationException>(() => io.Open(1));
    }
    private static void OrdinaryWins()
    {
        using var io = new Driver(); var f = io.Fake;
        using var waiting = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        var read = Task.Run(() => f.Device.ReadCore(f.Input, new byte[4], f.GetCurrent, (_, _, _, _, _, _) => true,
            (nint _, NativeOverlapped* _, out uint count) => { waiting.Set(); Check.True(release.Wait(4000)); count = 0; return true; }));
        try { Check.True(waiting.Wait(4000)); Check.Throws<InvalidOperationException>(() => io.Open(1)); } finally { release.Set(); }
        End(read); End(io.Open(1).DisposeAsync().AsTask());
    }
    private static void CancelRace()
    {
        using var io = new Driver(); var r = io.Open(1);
        for (int i = 0; i < 32; i++)
        {
            using var token = new CancellationTokenSource(); var pending = r.ReadAsync(token.Token).AsTask();
            var cancellation = Task.Run(token.Cancel); io.Finish(i);
            UsbReadBlock block;
            try { block = End(pending); } catch (OperationCanceledException ex) { Check.Equal(token.Token, ex.CancellationToken); block = End(r.ReadAsync().AsTask()); }
            End(cancellation); Check.Equal((byte)i, block.Data.Span[0]); block.Dispose();
        }
        End(r.DisposeAsync().AsTask());
    }
    private static void CloseError()
    {
        using var io = new Driver { CancelError = 5 }; var r = io.Open(1); var wait = r.ReadAsync().AsTask();
        var close = r.DisposeAsync().AsTask(); Check.True(!close.IsCompleted); io.Finish(0);
        Check.Equal(5, Check.Throws<UsbException>(() => End(close)).NativeErrorCode);
        Check.Throws<ObjectDisposedException>(() => End(wait)); Check.Throws<UsbException>(() => End(r.DisposeAsync().AsTask()));
    }

    private sealed class Driver : IDisposable
    {
        internal readonly Fake Fake = new();
        internal readonly IOException Injected = new("注入故障");
        private readonly List<nint> _ops = [];
        private readonly Dictionary<nint, int> _current = [];
        private readonly List<(int Error, uint Count)> _results = [];
        internal int ThrowQuery = -1, ThrowSubmit = -1, HoldOnCancel = -1, CancelError, CancelCalls, Terminals;
        internal int Count => _ops.Count;
        internal UsbReadSession Open(int depth, int size = 8) => OpenAt(Fake.Input, depth, size);
        internal UsbReadSession OpenAt(UsbEndpoint ep, int depth = 1, int size = 8) => Fake.Device.OpenReadSessionCore(ep, size, depth, Fake.GetCurrent, Submit, Query, Cancel);
        internal bool Submit(nint _, byte pipe, byte* data, uint size, uint* count, NativeOverlapped* ov)
        {
            lock (_ops) { int i = Count; if (i == ThrowSubmit) throw Injected; *data = (byte)i; _ops.Add((nint)ov); _current[(nint)ov] = i; _results.Add((996, 0)); }
            Marshal.SetLastPInvokeError(997); return false;
        }
        internal void Finish(int i, uint count = 1, int error = 0)
        {
            lock (_ops) { _results[i] = (error, count); Check.True(Kernel32Native.SetEvent(((NativeOverlapped*)_ops[i])->EventHandle & ~1)); }
        }
        internal void SetTerminalWithoutSignal(int i) { lock (_ops) _results[i] = (0, 1); }
        private bool Query(NativeOverlapped* ov, out uint count)
        {
            lock (_ops)
            {
                int i = _current[(nint)ov]; if (i == ThrowQuery) { ThrowQuery = -1; throw Injected; }
                (int error, count) = _results[i]; if (error != 996) Terminals++; Marshal.SetLastPInvokeError(error); return error == 0;
            }
        }
        private bool Cancel(NativeOverlapped* ov)
        {
            lock (_ops) { int i = _current[(nint)ov]; if (i != HoldOnCancel && CancelError == 0) Finish(i, error: 995); Interlocked.Increment(ref CancelCalls); }
            Marshal.SetLastPInvokeError(CancelError); return CancelError == 0;
        }
        public void Dispose() => Fake.Dispose();
    }
}
