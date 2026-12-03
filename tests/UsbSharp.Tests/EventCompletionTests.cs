using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Transfers;

internal static unsafe class EventCompletionTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("EventWait: 注册先于投递且不为未通知请求轮询", Pending),
        ("EventWait: 事件触发后自动查询并释放", Signal),
        ("EventWait: 立即完成也移除等待", Immediate),
        ("EventWait: 投递失败保留原生错误", SubmitFailure),
        ("EventWait: 投递抛异常后清理等待", SubmitException),
        ("EventWait: 最终原生错误完成等待", CompletionFailure),
        ("EventWait: 未完成通知后重新注册", IncompleteSignals),
        ("EventWait: 查询返回前到达的新信号不会丢失", SignalDuringQuery),
        ("EventWait: 投递返回前的通知不会提前查询", SignalDuringSubmit),
        ("EventWait: 注册时的早到通知也等待投递", EarlyNotification),
        ("EventWait: 投递前注册失败不提交 I/O", InitialRegistrationFailure),
        ("EventWait: 在途注册失败确认原生完成后才报错", RearmFailure),
        ("EventWait: 持续注册失败也保留原生最终错误", PersistentRegistrationFailure),
        ("EventWait: 通知后的查询异常先排空再报告", QueryFailure),
        ("EventWait: 立即完成查询异常可继续收尾", ImmediateQueryFailure),
        ("EventWait: 完成后的排队回调不再访问 native", LateCallbacks),
        ("EventWait: 多个请求独立等待和收尾", IndependentRequests),
        ("EventWait: 取消调用方等待不会提前释放", CanceledAwait),
        ("EventWait: 调用方丢弃 Task 后仍持有在途请求", RetainedWithoutCaller),
        ("EventWait: 不依赖调用方同步上下文", SynchronizationContext),
        ("EventWait: 异常完成长度仍清理等待", InvalidCount),
        ("EventPool: 复用事件收到过期通知时等待新请求的原生终态", ReusedEvent),
        ("EventPool: 缓存有界，关闭期间仍由在途请求独占事件", ClosePool),
        ("EventPool: 丢弃会话时常驻等待可被回收", ForgottenPool),
        ("System: 命名管道真实挂起读取由事件完成", SystemPipeRead),
        ("System: 真实 CancelIoEx 后等待原生错误收尾", SystemPipeCancel),
    ];

    private static void Pending()
    {
        using var fake = new FakeIo();
        int caller = Environment.CurrentManagedThreadId;
        Task<int> task = fake.Start();
        Check.Equal(caller, fake.SubmitThread);
        Check.Equal(1, fake.RegistrationCalls);
        Check.True(!task.Wait(TimeSpan.FromMilliseconds(100)));
        Check.Equal(0, fake.QueryCalls);
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void Signal()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.Complete();
        Check.Equal(3, fake.Result());
        Check.True(fake.Memory.GetSpan()[..3].SequenceEqual(fake.Data));
        Check.Equal(1, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void Immediate()
    {
        using var fake = new FakeIo { Immediate = true, CompletionError = 0 };
        Check.Equal(3, fake.Start().GetAwaiter().GetResult());
        Check.Equal(1, fake.RegistrationCalls);
        fake.CheckReleased();
    }

    private static void SubmitFailure()
    {
        using var fake = new FakeIo { SubmitError = 5 };
        fake.Start();
        var error = Check.Throws<UsbException>(() => fake.Result());
        Check.Equal("WinUsb_ReadPipe", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal((byte?)0x81, error.PipeId);
        Check.Equal(0, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void SubmitException()
    {
        using var fake = new FakeIo { ThrowSubmit = true };
        fake.Start();
        Check.Throws<InvalidOperationException>(() => fake.Result());
        fake.CheckReleased();
    }

    private static void CompletionFailure()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.Complete(995);
        var error = Check.Throws<UsbException>(() => fake.Result());
        Check.Equal("WinUsb_GetOverlappedResult", error.Operation);
        Check.Equal(995, error.NativeErrorCode);
        fake.CheckReleased();
    }

    private static void IncompleteSignals()
    {
        using var fake = new FakeIo();
        fake.Start();
        for (int index = 0; index < 20; index++)
        {
            fake.Signal();
            fake.WaitForQuery();
            Check.True(!fake.PendingTask!.IsCompleted);
            Check.Equal(0, fake.Memory.UnpinCalls);
        }
        fake.Complete();
        Check.Equal(3, fake.Result());
        Check.Equal(21, fake.QueryCalls);
        Check.Equal(21, fake.RegistrationCalls);
    }

    private static void SignalDuringQuery()
    {
        using var fake = new FakeIo();
        fake.AfterQuery = index => { if (index == 1) fake.Complete(); };
        fake.Start();
        fake.Signal();
        Check.Equal(3, fake.Result());
        Check.Equal(2, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void SignalDuringSubmit()
    {
        using var fake = new FakeIo();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        fake.BeforeSubmitReturn = () =>
        {
            fake.Complete();
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)));
            Check.Equal(0, fake.QueryCalls);
            Check.Equal(0, fake.Memory.UnpinCalls);
        };
        Task submit = Task.Run(() => { fake.Start(); });
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!submit.Wait(TimeSpan.FromMilliseconds(100)));
        }
        finally
        {
            resume.Set();
            submit.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        Check.Equal(3, fake.Result());
        fake.CheckReleased();
    }

    private static void EarlyNotification()
    {
        using var fake = new FakeIo { NotifyDuringRegistration = true };
        fake.Start();
        fake.WaitForQuery();
        Check.Equal(1, fake.SubmitCalls);
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void InitialRegistrationFailure()
    {
        using var fake = new FakeIo { FailRegistrationAt = 1 };
        fake.Start();
        var error = Check.Throws<InvalidOperationException>(() => fake.Result());
        Check.Equal("模拟等待注册失败。", error.Message);
        Check.Equal(0, fake.SubmitCalls);
        fake.CheckReleased();
    }

    private static void RearmFailure()
    {
        using var fake = new FakeIo { FailRegistrationAt = 2 };
        fake.Start();
        fake.Signal();
        Check.True(fake.RegistrationFailed.Wait(TimeSpan.FromSeconds(5)));
        Check.True(!fake.PendingTask!.IsCompleted);
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete();
        var error = Check.Throws<InvalidOperationException>(() => fake.Result());
        Check.Equal("模拟等待注册失败。", error.Message);
        fake.CheckReleased();
    }

    private static void PersistentRegistrationFailure()
    {
        using var fake = new FakeIo { FailRegistrationAt = 2, FailAllLaterRegistrations = true };
        fake.Start();
        fake.Signal();
        Check.True(fake.RegistrationFailed.Wait(TimeSpan.FromSeconds(5)));
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete(995);
        var error = Check.Throws<UsbException>(() => fake.Result());
        Check.Equal(995, error.NativeErrorCode);
        fake.CheckReleased();
    }

    private static void QueryFailure()
    {
        using var fake = new FakeIo { QueryThrowsAt = 1 };
        fake.Start();
        fake.Signal();
        fake.WaitForQuery();
        Check.True(!fake.PendingTask!.IsCompleted);
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete();
        var error = Check.Throws<InvalidOperationException>(() => fake.Result());
        Check.Equal("模拟结果查询失败。", error.Message);
        fake.CheckReleased();
    }

    private static void ImmediateQueryFailure()
    {
        using var fake = new FakeIo { Immediate = true, CompletionError = 0, QueryThrowsAt = 1 };
        fake.Start(); // 未设置事件，必须通过异常后的查询继续收尾。
        var error = Check.Throws<InvalidOperationException>(() => fake.Result());
        Check.Equal("模拟结果查询失败。", error.Message);
        Check.Equal(2, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void LateCallbacks()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.Complete();
        Check.Equal(3, fake.Result());
        fake.InvokeRecordedCallbacks();
        fake.InvokeRecordedCallbacks();
        Check.Equal(1, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void IndependentRequests()
    {
        using var first = new FakeIo();
        using var second = new FakeIo();
        first.Start();
        second.Start();
        first.Complete();
        Check.Equal(3, first.Result());
        Check.True(!second.PendingTask!.Wait(TimeSpan.FromMilliseconds(100)));
        Check.Equal(0, second.QueryCalls);
        Check.Equal(0, second.Memory.UnpinCalls);
        second.Complete();
        Check.Equal(3, second.Result());
    }

    private static void CanceledAwait()
    {
        using var fake = new FakeIo();
        using var cancellation = new CancellationTokenSource();
        Task<int> waiting = fake.Start().WaitAsync(cancellation.Token);
        cancellation.Cancel();
        Check.Throws<OperationCanceledException>(() => waiting.GetAwaiter().GetResult());
        Check.True(!fake.PendingTask!.IsCompleted);
        Check.Equal(0, fake.Memory.UnpinCalls);
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void RetainedWithoutCaller()
    {
        using var memory = new CountingMemory();
        var pending = ForgetTask(memory);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check.True(pending.Task.TryGetTarget(out Task<int>? task), "在途协调器失去等待注册的强引用。");
        Check.Equal(0, memory.UnpinCalls);
        Check.True(Kernel32Native.SetEvent(pending.Event));
        Check.Equal(0, task!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Check.Equal(1, memory.UnpinCalls);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<Task<int>> Task, nint Event) ForgetTask(CountingMemory memory)
    {
        nint eventHandle = 0;
        Task<int> task = OverlappedRequest.RunAsync(memory.Memory, "WinUsb_ReadPipe",
            (data, length, overlapped) =>
            {
                eventHandle = overlapped->EventHandle & ~((nint)1);
                Marshal.SetLastPInvokeError(997);
                return false;
            },
            static (NativeOverlapped* overlapped, out uint count) => { count = 0; return true; });
        return (new WeakReference<Task<int>>(task), eventHandle);
    }

    private static void SynchronizationContext()
    {
        using var fake = new FakeIo();
        var context = new RejectingContext();
        var previous = System.Threading.SynchronizationContext.Current;
        try
        {
            System.Threading.SynchronizationContext.SetSynchronizationContext(context);
            fake.Start();
        }
        finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previous); }
        fake.Complete();
        Check.Equal(3, fake.Result());
        Check.Equal(0, context.PostCalls);
    }

    private static void InvalidCount()
    {
        using var fake = new FakeIo { ReportedCount = uint.MaxValue };
        fake.Start();
        fake.Complete();
        Check.Throws<InvalidDataException>(() => fake.Result());
        fake.CheckReleased();
    }

    private static void ReusedEvent()
    {
        using var pool = new PipeEventPool();
        using var memory = new CountingMemory();
        using var queried = new ManualResetEventSlim();
        int error = 996;
        using var first = new OverlappedRequest(memory.Memory, "read", pool: pool);
        Task<int> done = first.StartWithNotifications(0, static (_, _, _, _) => true,
            static (NativeOverlapped* _, out uint count) => { count = 3; return true; }, null, default, null);
        Check.Equal(3, done.GetAwaiter().GetResult());

        using var next = new OverlappedRequest(memory.Memory, "read", pool: pool);
        Check.True(ReferenceEquals(first.CompletionEvent, next.CompletionEvent));
        Task<int> pending = next.StartWithNotifications(0, static (_, _, _, _) =>
        {
            Marshal.SetLastPInvokeError(997);
            return false;
        }, (NativeOverlapped* _, out uint count) =>
        {
            int result = Volatile.Read(ref error);
            count = 1;
            queried.Set();
            Marshal.SetLastPInvokeError(result);
            return result == 0;
        }, null, default, null);
        first.OnSignal(); // 上一笔的回调在旧请求上迟到。
        Check.True(!queried.IsSet);
        var signal = (EventWaitHandle)next.CompletionEvent;
        signal.Set(); // 槽收到旧信号，但当前请求尚未结束。
        Check.True(queried.Wait(TimeSpan.FromSeconds(5)));
        Check.True(!pending.IsCompleted && memory.UnpinCalls == 1);
        Volatile.Write(ref error, 0);
        signal.Set();
        Check.Equal(1, pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Check.Equal(2, memory.UnpinCalls);
    }

    private static void ClosePool()
    {
        using var pool = new PipeEventPool();
        var slots = Enumerable.Range(0, 6).Select(_ => pool.Rent()).ToArray();
        var handles = slots.Select(slot => slot.Event.SafeWaitHandle).ToArray();
        Check.Equal(6, handles.Select(h => h.DangerousGetHandle()).Distinct().Count());
        foreach (var slot in slots.Take(5)) slot.Return();
        Check.True(SpinWait.SpinUntil(() => handles[4].IsClosed, TimeSpan.FromSeconds(5)));
        pool.Dispose();
        Check.Throws<ObjectDisposedException>(() => pool.Rent());
        Check.True(!handles[5].IsClosed);
        slots[5].Return();
        Check.True(SpinWait.SpinUntil(() => handles.All(h => h.IsClosed), TimeSpan.FromSeconds(5)));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Pool, SafeWaitHandle Handle) ForgetIdlePool()
    {
        var pool = new PipeEventPool();
        var slot = pool.Rent();
        var handle = slot.Event.SafeWaitHandle;
        slot.Return();
        return (new WeakReference(pool), handle);
    }

    private static void ForgottenPool()
    {
        var abandoned = ForgetIdlePool();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check.True(!abandoned.Pool.IsAlive);
        Check.True(SpinWait.SpinUntil(() => abandoned.Handle.IsClosed, TimeSpan.FromSeconds(5)));
    }

    private static void SystemPipeRead() => WithPipe(cancel: false);
    private static void SystemPipeCancel() => WithPipe(cancel: true);

    private static void WithPipe(bool cancel)
    {
        string name = $"UsbSharp-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task connect = server.WaitForConnectionAsync();
        client.Connect(5000);
        connect.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        SafePipeHandle handle = server.SafePipeHandle;
        using var memory = new CountingMemory();
        Task<int> task = OverlappedRequest.RunAsync(memory.Memory, "ReadFile",
            (data, length, overlapped) => PipeIo.ReadFile(handle, data, length, null, overlapped),
            (NativeOverlapped* overlapped, out uint count) => PipeIo.GetOverlappedResult(handle, overlapped, out count, false));
        try
        {
            Check.True(!task.IsCompleted, "无数据管道读取没有进入挂起状态。");
            Check.Equal(0, memory.UnpinCalls);
            if (cancel)
            {
                Check.True(PipeIo.CancelIoEx(handle, null));
                var error = Check.Throws<UsbException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                Check.Equal(995, error.NativeErrorCode);
            }
            else
            {
                byte[] data = [0x11, 0x22, 0x33];
                client.Write(data);
                Check.Equal(data.Length, task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
                Check.True(memory.GetSpan()[..data.Length].SequenceEqual(data));
            }
            Check.Equal(1, memory.UnpinCalls);
        }
        finally
        {
            if (!task.IsCompleted)
            {
                PipeIo.CancelIoEx(handle, null); // 独占测试句柄；清理时不使用可能已释放的 OVERLAPPED 地址。
                try { task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
                catch (UsbException) when (task.IsCompleted) { }
            }
        }
    }

    private sealed class FakeIo : IDisposable
    {
        internal readonly CountingMemory Memory = new();
        internal readonly ManualResetEventSlim RegistrationFailed = new();
        private readonly SemaphoreSlim _queries = new(0);
        private readonly List<(WaitOrTimerCallback Callback, object State)> _callbacks = [];
        internal Task<int>? PendingTask;
        private SafeWaitHandle? _event;
        private byte* _buffer;
        private nint _eventHandle;
        internal byte[] Data = [0x11, 0x22, 0x33];
        internal int SubmitCalls, QueryCalls, RegistrationCalls, SubmitThread;
        internal int SubmitError = 997, CompletionError = 996, FailRegistrationAt, QueryThrowsAt;
        internal bool Immediate, ThrowSubmit, FailAllLaterRegistrations, NotifyDuringRegistration;
        internal uint? ReportedCount;
        internal Action? BeforeSubmitReturn;
        internal Action<int>? AfterQuery;

        internal Task<int> Start() => PendingTask = OverlappedRequest.RunAsync(
            Memory.Memory, "WinUsb_ReadPipe", Submit, Query, 0x81, Register);

        private RegisteredWaitHandle Register(WaitHandle handle, WaitOrTimerCallback callback, object state)
        {
            int index = Interlocked.Increment(ref RegistrationCalls);
            _event = handle.SafeWaitHandle;
            if (FailRegistrationAt == index || (FailAllLaterRegistrations && index >= FailRegistrationAt))
            {
                RegistrationFailed.Set();
                throw new InvalidOperationException("模拟等待注册失败。");
            }
            lock (_callbacks) _callbacks.Add((callback, state));
            if (NotifyDuringRegistration && index == 1) callback(state, false);
            return ThreadPool.UnsafeRegisterWaitForSingleObject(handle, callback, state, Timeout.Infinite, true);
        }

        private bool Submit(byte* buffer, uint length, NativeOverlapped* overlapped)
        {
            Interlocked.Increment(ref SubmitCalls);
            Check.True(RegistrationCalls != 0 && QueryCalls == 0);
            SubmitThread = Environment.CurrentManagedThreadId;
            if (ThrowSubmit) throw new InvalidOperationException("模拟投递失败。");
            _buffer = buffer;
            _eventHandle = overlapped->EventHandle & ~((nint)1);
            BeforeSubmitReturn?.Invoke();
            Marshal.SetLastPInvokeError(Immediate ? 5 : SubmitError);
            return Immediate;
        }

        private bool Query(NativeOverlapped* overlapped, out uint count)
        {
            int index = Interlocked.Increment(ref QueryCalls);
            Check.True(SubmitCalls == 1 && Memory.UnpinCalls == 0 && !_event!.IsClosed);
            if (index == QueryThrowsAt)
            {
                _queries.Release();
                throw new InvalidOperationException("模拟结果查询失败。");
            }
            int error = Volatile.Read(ref CompletionError);
            if (error == 0) Data.AsSpan().CopyTo(new Span<byte>(_buffer, 16));
            count = ReportedCount ?? (uint)Data.Length;
            AfterQuery?.Invoke(index);
            _queries.Release();
            Marshal.SetLastPInvokeError(error == 0 ? 5 : error);
            return error == 0;
        }

        internal void Signal() => Check.True(Kernel32Native.SetEvent(_eventHandle));
        internal void Complete(int error = 0) { Volatile.Write(ref CompletionError, error); Signal(); }
        internal void WaitForQuery() => Check.True(_queries.Wait(TimeSpan.FromSeconds(5)));
        internal int Result() => PendingTask!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        internal void CheckReleased()
        {
            Check.Equal(1, Memory.PinCalls);
            Check.Equal(1, Memory.UnpinCalls);
            Check.True(_event!.IsClosed && PendingTask!.IsCompleted);
        }
        internal void InvokeRecordedCallbacks()
        {
            (WaitOrTimerCallback Callback, object State)[] callbacks;
            lock (_callbacks) callbacks = _callbacks.ToArray();
            foreach (var callback in callbacks) callback.Callback(callback.State, false);
        }
        public void Dispose()
        {
            if (PendingTask is not null)
            {
                if (!PendingTask.IsCompleted && Memory.UnpinCalls == 0 && SubmitCalls != 0) Complete();
                try { Result(); }
                catch (Exception) when (PendingTask.IsCompleted) { }
            }
            ((IDisposable)Memory).Dispose();
            _queries.Dispose();
            RegistrationFailed.Dispose();
        }
    }

    private sealed class CountingMemory : MemoryManager<byte>
    {
        private readonly byte[] _data = new byte[16];
        private GCHandle _pin;
        internal int PinCalls, UnpinCalls;
        public override Span<byte> GetSpan() => _data;
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            Interlocked.Increment(ref PinCalls);
            _pin = GCHandle.Alloc(_data, GCHandleType.Pinned);
            return new MemoryHandle((byte*)_pin.AddrOfPinnedObject() + elementIndex, default, this);
        }
        public override void Unpin() { _pin.Free(); Interlocked.Increment(ref UnpinCalls); }
        protected override void Dispose(bool disposing) => Check.True(!_pin.IsAllocated);
    }

    private sealed class RejectingContext : System.Threading.SynchronizationContext
    {
        internal int PostCalls;
        public override void Post(SendOrPostCallback callback, object? state)
        {
            Interlocked.Increment(ref PostCalls);
            throw new InvalidOperationException("等待协调器不应请求调用方上下文。");
        }
    }

    private static class PipeIo
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadFile(SafeHandle handle, byte* buffer, uint length,
            uint* transferred, NativeOverlapped* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(SafeHandle handle, NativeOverlapped* overlapped,
            out uint count, [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CancelIoEx(SafeHandle handle, NativeOverlapped* overlapped);
    }
}
