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
        ("ReadSession: 立即完成的查询抛异常后无第二个事件也能排空四槽", () => QueryFailure(batch: false, immediate: true)),
        ("ReadSession: 注册等待的查询抛异常后无第二个事件也能排空四槽", () => QueryFailure(batch: false, immediate: false)),
        ("ReadSession: 批量等待的查询抛异常后无第二个事件也能排空四槽", () => QueryFailure(batch: true, immediate: false)),
        ("ReadSession: 注册等待下短读、零字节、迟到事件和取消", () => Lifetime(false)),
        ("ReadSession: 批量等待下短读、零字节、迟到事件和取消", () => Lifetime(true))
    ];

    private static unsafe void QueryFailure(bool batch, bool immediate)
    {
        const int target = 2, depth = 4;
        var failure = new IOException("第一次查询抛出的异常");
        var pointers = new nint[depth];
        var signals = new nint[depth];
        int submitted = 0, targetQueries = 0, terminal = 0, released = 0;
        using var polled = new ManualResetEventSlim();
        var session = new ReusableReadSession((Submit, Query, Cancel, () => Interlocked.Increment(ref released)), depth, 32, batch);
        bool verified = false;
        try
        {
            var operations = Enumerable.Range(0, depth).Select(session.Submit).ToArray();
            var reads = operations.Select(op => op.Completion.AsTask()).ToArray();
            if (!immediate) Signal(target); // 挂起路径上唯一一次正常完成通知。
            Check.True(polled.Wait(TimeSpan.FromSeconds(3)), "查询抛出后没有主动重查。");
            Task close = session.DisposeAsync().AsTask();
            Check.True(SpinWait.SpinUntil(() => Volatile.Read(ref released) == depth - 1, TimeSpan.FromSeconds(3)));
            Check.True(!close.IsCompleted && !reads[target].IsCompleted);
            Volatile.Write(ref terminal, 1); // 第三笔现在才有终态，驱动不再发事件。
            close.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
            var observed = Check.Throws<IOException>(() => reads[target].GetAwaiter().GetResult());
            Check.True(ReferenceEquals(failure, observed));
            for (int i = 0; i < depth; i++)
            {
                if (i != target) Check.Throws<OperationCanceledException>(() => reads[i].GetAwaiter().GetResult());
                operations[i].Dispose();
            }
            Check.Equal(depth, released);
            verified = true;
        }
        finally
        {
            // 失败退出时也允许旧实现结束，以便输出具体断言。
            Volatile.Write(ref terminal, 1);
            if (!verified && pointers[target] != 0 && released < submitted) Signal(target);
            session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        }

        bool Submit(byte* buffer, uint size, NativeOverlapped* ov)
        {
            int index = submitted++;
            pointers[index] = (nint)ov;
            signals[index] = ov->EventHandle & ~1;
            if (immediate && index == target) return true;
            Marshal.SetLastPInvokeError(997);
            return false;
        }
        bool Query(NativeOverlapped* ov, out uint length)
        {
            length = 0;
            if ((nint)ov != pointers[target]) { Marshal.SetLastPInvokeError(995); return false; }
            switch (Interlocked.Increment(ref targetQueries))
            {
                case 1: throw failure;
                case 2 when Volatile.Read(ref terminal) == 0: throw new IOException("再次查询时抛出");
            }
            if (Volatile.Read(ref terminal) != 0)
            {
                if (immediate) return true;
                Marshal.SetLastPInvokeError(995);
                return false;
            }
            polled.Set();
            Marshal.SetLastPInvokeError(996);
            return false;
        }
        bool Cancel(NativeOverlapped* ov)
        {
            if ((nint)ov != pointers[target]) Check.True(Kernel32Native.SetEvent(ov->EventHandle & ~1));
            return true;
        }
        void Signal(int slot) => Check.True(Kernel32Native.SetEvent(signals[slot]));
    }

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

    internal static async Task ReopenAsync(bool batch, int rounds, bool queryFault = false)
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
                Console.WriteLine(JsonSerializer.Serialize(new { round, batch, queryFault, process.HandleCount, process.PrivateMemorySize64, HeapBytes = GC.GetTotalMemory(false) }));
            }
        }
        Check.Equal(firmware, await BoardLifetimeTests.ReadBoardVersionAsync(path));

        async Task RunRound()
        {
            await using var device = UsbDevice.Open(path);
            var endpoint = device.GetAssociatedInterface(1).QueryEndpoints().Single(e => e.PipeId == 0x81);
            var injected = new IOException("真机第三笔读取的查询异常");
            var notice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var session = queryFault ? WithQueryFault(device, endpoint, batch, injected, notice)
                : new ReusableReadSession(device, endpoint, 4, 4096, batch);
            var reads = Enumerable.Range(0, 4).Select(session.Submit).ToArray();
            var pending = reads.Select(r => r.Completion.AsTask()).ToArray();
            reads[2].Cancel();
            if (queryFault) await notice.Task.WaitAsync(TimeSpan.FromSeconds(5));
            else await CheckCancel(pending[2]);
            Check.True(!pending[0].IsCompleted && !pending[1].IsCompleted && !pending[3].IsCompleted);
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            for (int i = 0; i < reads.Length; i++)
            {
                if (i == 2 && queryFault)
                {
                    var actual = Check.Throws<IOException>(() => pending[i].WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                    Check.True(ReferenceEquals(injected, actual));
                }
                else await CheckCancel(pending[i]);
                reads[i].Dispose();
            }
        }
        static async Task CheckCancel(Task<int> read)
        {
            try { await read.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (read.IsCanceled) { return; }
            throw new InvalidOperationException("要求空闲数据端点上的在途读取以取消结束。");
        }
    }

    // 只让第三笔的第一次托管查询抛出；提交、事件、取消以及后续查询均使用真实 WinUSB。
    private static unsafe ReusableReadSession WithQueryFault(UsbDevice device, UsbEndpoint endpoint, bool batch,
        IOException failure, TaskCompletionSource notice)
    {
        var io = device.BindReadExperiment(endpoint);
        nint target = 0;
        int submitted = 0;
        return new ReusableReadSession((Submit, Query, io.Cancel, io.Release), 4, 4096, batch);

        bool Submit(byte* data, uint size, NativeOverlapped* ov)
        {
            if (++submitted == 3) Volatile.Write(ref target, (nint)ov);
            return io.Submit(data, size, ov);
        }
        bool Query(NativeOverlapped* ov, out uint count)
        {
            if ((nint)ov == Volatile.Read(ref target) && notice.TrySetResult()) throw failure;
            return io.Query(ov, out count);
        }
    }
}
