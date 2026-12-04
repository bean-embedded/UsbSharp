using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static class Program
{
    private static void Main(string[] args)
    {
        foreach (bool pending in new[] { false, true })
        foreach (bool cancellable in new[] { false, true })
        {
            Run(pending, cancellable, 512);
            for (int round = 1; round <= 3; round++)
            {
                var (bytes, count) = Run(pending, cancellable, 4096);
                Console.WriteLine($"{args[0]} {(pending ? "pending" : "ready")} token={cancellable} round={round} bytesPerCall={bytes/4096d:F3} frames={count}");
            }
        }
    }

    private static unsafe (long, int) Run(bool pending, bool cancellable, int count)
    {
        using var lifetime = new CancellationTokenSource();
        CancellationToken token = cancellable ? lifetime.Token : default;
        nint handle = 0;
        int ready = 0, cancelled = 0, total = 0, received = 0;
        long measured = 0;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var reader = new UsbReadSession(new object(), 0x81, 512, 1, Submit, Query, Cancel, () => {});
        try
        {
            for (int i = 0; i < count; i++)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                var result = reader.ReadAsync(token);
                measured += GC.GetAllocatedBytesForCurrentThread() - before;
                if (result.IsCompleted == pending) throw new Exception("unexpected completion mode");
                Task<UsbReadBlock>? waiting = null;
                if (pending)
                {
                    Volatile.Write(ref ready, 1);
                    if (!Kernel32Native.SetEvent(handle)) throw new Exception("SetEvent failed");
                    waiting = result.AsTask(); waiting.Wait(watchdog.Token);
                }
                using var block = waiting is null ? result.GetAwaiter().GetResult() : waiting.GetAwaiter().GetResult();
                if (block.Data.Length != 8 || block.Data.Span[0] != 0x5a) throw new Exception("content mismatch");
                received++;
            }
        }
        finally { reader.DisposeAsync().AsTask().Wait(watchdog.Token); }
        if(total != count + 1) throw new Exception("submit count mismatch");
        return (measured,received);

        bool Submit(byte* buf, uint size, NativeOverlapped* ov)
        {
            handle = ov->EventHandle & ~(nint)1;
            total++;
            buf[0] = 0x5a;
            Volatile.Write(ref ready, pending ? 0 : 1);
            if (!pending) return true;
            Marshal.SetLastPInvokeError(997);
            return false;
        }
        bool Query(NativeOverlapped* ov, out uint length)
        {
            length = 0;
            if (Volatile.Read(ref cancelled) != 0) { Marshal.SetLastPInvokeError(995); return false; }
            if (Volatile.Read(ref ready) == 0) { Marshal.SetLastPInvokeError(996); return false; }
            length = 8; return true;
        }
        bool Cancel(NativeOverlapped* ov)
        {
            Volatile.Write(ref cancelled,1);
            return Kernel32Native.SetEvent(ov->EventHandle & ~(nint)1);
        }
    }
}
