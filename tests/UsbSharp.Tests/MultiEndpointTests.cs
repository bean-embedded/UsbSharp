using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Transfers;

internal static unsafe class MultiEndpointTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("多端点会话：同管道保持顺序，其他管道可先交付，缓冲区可复用", OrderedPipes),
        ("多端点会话：取消先作用于全部在途请求，再逐笔排空", CancelAndDrain),
        ("多端点会话：查询失败且等待令牌取消时，仍确认终态", QueryFailure)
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
