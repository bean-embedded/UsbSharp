using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Benchmarks;
using UsbSharp.Interop;

internal static class ReadSessionTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("ReadSession: 注册等待下短读、零字节、迟到事件和取消", () => Lifetime(false)),
        ("ReadSession: 批量等待下短读、零字节、迟到事件和取消", () => Lifetime(true))
    ];

    private static unsafe void Lifetime(bool batch)
    {
        nint[] pointers = new nint[2], buffers = new nint[2];
        int[] errors = [0, 0], lengths = [2, 0];
        using var incompleteQuery = new ManualResetEventSlim();
        int calls = 0, releases = 0, cancellations = 0;
        var session = new ReusableReadSession((Submit, Query, Cancel, () => Interlocked.Increment(ref releases)), 2, 32, batch);
        try
        {
            var first = session.Submit(0);
            Check.Equal(2, first.Completion.GetAwaiter().GetResult());
            Check.Equal((byte)42, first.Data.Span[0]);
            Check.Throws<InvalidOperationException>(() => { _ = first.Completion; });
            Check.Throws<InvalidOperationException>(() => session.Submit(0));
            first.Dispose();
            var reuse = session.Submit(0);
            var read = reuse.Completion.AsTask();
            var other = session.Submit(1);
            var otherRead = other.Completion.AsTask();
            // 上一轮的信号迟到。Windows 查询仍返回未完成，旧租约的取消也不得影响新读。
            Signal(0);
            Check.True(incompleteQuery.Wait(TimeSpan.FromSeconds(4)));
            first.Cancel();
            Check.True(!read.IsCompleted && cancellations == 0);
            other.Cancel();
            Volatile.Write(ref errors[1], 995);
            Signal(1);
            Check.Throws<OperationCanceledException>(() => otherRead.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult());
            other.Dispose();
            Check.True(!read.IsCompleted);
            lengths[0] = 0;
            Volatile.Write(ref errors[0], 0);
            Signal(0);
            Check.Equal(0, read.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult());
            Check.Equal(0, reuse.Data.Length);
            reuse.Dispose();
            Check.Throws<InvalidOperationException>(() => first.Dispose());
            var last = session.Submit(0);
            var closing = session.DisposeAsync().AsTask();
            Check.True(!closing.IsCompleted);
            Volatile.Write(ref errors[0], 995);
            Signal(0);
            closing.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            Check.Throws<OperationCanceledException>(() => last.Completion.GetAwaiter().GetResult());
            last.Dispose();
            Check.Equal(4, releases);
        }
        finally
        {
            if (releases < calls)
            {
                for (int i = 0; i < pointers.Length; i++)
                    if (pointers[i] != 0) { Volatile.Write(ref errors[i], 995); Signal(i); }
            }
            session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        return;

        bool Submit(byte* buffer, uint size, NativeOverlapped* ov)
        {
            int index = ++calls == 3 ? 1 : 0;
            if (pointers[index] != 0)
            {
                Check.Equal(pointers[index], (nint)ov);
                Check.Equal(buffers[index], (nint)buffer);
            }
            pointers[index] = (nint)ov;
            buffers[index] = (nint)buffer;
            buffer[0] = 42;
            if (calls == 1) return true;
            Volatile.Write(ref errors[index], 996);
            Marshal.SetLastPInvokeError(997);
            return false;
        }
        bool Query(NativeOverlapped* ov, out uint size)
        {
            int index = (nint)ov == pointers[0] ? 0 : 1;
            int error = Volatile.Read(ref errors[index]);
            size = (uint)lengths[index];
            if (error == 996) incompleteQuery.Set();
            Marshal.SetLastPInvokeError(error);
            return error == 0;
        }
        bool Cancel(NativeOverlapped* ov) { Interlocked.Increment(ref cancellations); return true; }
        void Signal(int index) => Check.True(Kernel32Native.SetEvent(((NativeOverlapped*)pointers[index])->EventHandle & ~1));
    }

    internal static async Task ReopenAsync(bool batch, int rounds)
    {
        string path = Usb2CanFdBoard.FindSingle().DevicePath;
        string firmware = await BoardLifetimeTests.ReadBoardVersionAsync(path);
        using var process = Process.GetCurrentProcess();
        for (int round = 1; round <= rounds; round++)
        {
            await RunRound();
            if (round % 8 == 0 || round == rounds)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                process.Refresh();
                Console.WriteLine(JsonSerializer.Serialize(new { round, batch, process.HandleCount, process.PrivateMemorySize64, HeapBytes = GC.GetTotalMemory(false) }));
            }
        }
        Check.Equal(firmware, await BoardLifetimeTests.ReadBoardVersionAsync(path));

        async Task RunRound()
        {
            await using var device = UsbDevice.Open(path);
            var endpoint = device.GetAssociatedInterface(1).QueryEndpoints().Single(e => e.PipeId == 0x81);
            await using var session = new ReusableReadSession(device, endpoint, 4, 4096, batch);
            var reads = Enumerable.Range(0, 4).Select(session.Submit).ToArray();
            var pending = reads.Select(r => r.Completion.AsTask()).ToArray();
            reads[2].Cancel();
            await CheckCancel(pending[2]);
            Check.True(!pending[0].IsCompleted && !pending[1].IsCompleted && !pending[3].IsCompleted);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < reads.Length; i++) { await CheckCancel(pending[i]); reads[i].Dispose(); }
        }
        static async Task CheckCancel(Task<int> read)
        {
            try { await read.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (read.IsCanceled) { return; }
            throw new InvalidOperationException("要求空闲数据端点上的在途读取以取消结束。");
        }
    }
}
