using System.Buffers;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using UsbSharp.Interop;
#if !WINDOWS
using WinUsbOwner = UsbSharp.WinUsb.UsbDevice;
#else
using WinUsbOwner = UsbSharp.UsbDevice;
#endif

namespace UsbSharp.Transfers;

/// <summary>持有单次传输的固定缓冲区及 OVERLAPPED，确认原生终态后完成任务。</summary>
internal unsafe partial class OverlappedRequest : TaskCompletionSource<int>, IDisposable
{
    // 委托只能包裹一次原生调用；查询必须使用 bWait=false。
    internal delegate bool SubmitNative(byte* buffer, uint length, NativeOverlapped* overlapped);
    internal delegate bool SubmitNative<in TState>(TState state, byte* buffer, uint length, NativeOverlapped* overlapped);
    internal static bool InvokeSubmit(SubmitNative submit, byte* buffer, uint length, NativeOverlapped* overlapped)
        => submit(buffer, length, overlapped);
    internal delegate bool QueryNative(NativeOverlapped* overlapped, out uint transferred);

    internal delegate bool CancelNative(NativeOverlapped* overlapped);

    private enum State { Created, Submitting, Pending, Completed }

    // 请求实例只在库内使用；请求锁串行化提交、取消和完成查询。
    private readonly EventWaitHandle? _event;
    private readonly PipeCompletionPort? _port;
    private readonly PipeEventPool.Slot? _slot;
    private int _length;
    private PortOperation? _lease;
    private readonly string _operation;
    private readonly byte? _pipeId;
    private readonly WinUsbOwner? _unpinOwner;
    private MemoryHandle _pin;
    private NativeOverlapped* _overlapped;
    private State _state;

    internal OverlappedRequest(ReadOnlyMemory<byte> buffer, string operation, byte? pipeId = null, WinUsbOwner? owner = null,
        PipeEventPool? pool = null, PipeCompletionPort? port = null)
        : base(port is not null ? TaskCreationOptions.None : TaskCreationOptions.RunContinuationsAsynchronously)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        _length = buffer.Length;
        _operation = operation;
        _port = port;
        _pipeId = pipeId;

        if (owner is not null && MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(buffer, out _))
            _unpinOwner = owner;
        MemoryHandle pin = buffer.Pin();
        ManualResetEvent? createdEvent = null;
        NativeOverlapped* allocated = null;
        try
        {
            if (_length != 0 && pin.Pointer == null)
                throw new InvalidOperationException("非空缓冲区的 Pin 未返回有效地址。");
            _slot = pool?.Rent();
            if (port is null) _event = _slot is null ? createdEvent = new ManualResetEvent(false) : _slot.Event;
            // 尾部 1 字节仅为空传输提供有效地址，不计入 BufferLength。
            allocated = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped) + 1);
            // The event backend suppresses IOCP delivery. A port-backed request leaves hEvent zero.
            if (_event is not null) allocated->EventHandle = _event.SafeWaitHandle.DangerousGetHandle() | 1;
            _overlapped = allocated;
            _pin = pin;
        }
        catch
        {
            NativeMemory.Free(allocated);
            try { _slot?.Return(); createdEvent?.Dispose(); }
            finally { Unpin(pin); }
            throw;
        }
    }

    // Only array-backed IOCP operations use this constructor. Each use gets its own
    // completion source and cancellation identity; the native address is per operation.
    protected OverlappedRequest(string operation, byte pipeId, PipeCompletionPort port)
    {
        _operation = operation;
        _pipeId = pipeId;
        _port = port;
    }

    protected byte PortPipeId => _pipeId!.Value;

    protected void PreparePortArray(ReadOnlyMemory<byte> buffer)
    {
        lock (this)
        {
            var next = new PortOperation(this);
            var pin = buffer.Pin();
            try { _overlapped = (NativeOverlapped*)NativeMemory.AllocZeroed((nuint)sizeof(NativeOverlapped) + 1); }
            catch { pin.Dispose(); throw; }
            _pin = pin;
            _length = buffer.Length;
            _lease = next;
            _state = State.Created;
        }
    }

    internal sealed class PortOperation(OverlappedRequest request) : TaskCompletionSource<int>, IThreadPoolWorkItem
    {
        internal OverlappedRequest Request => request;
        internal void QueueCancellation() => request._port!.QueueCancellation(this);

        public void Execute()
        {
            lock (request)
            {
                if (ReferenceEquals(request._lease, this)) request.CancelPending();
            }
        }
    }

    internal Task<int> Completion => _lease?.Task ?? Task;

    /// <summary>上层只能借用此事件注册等待，不能关闭、设置或重置它。</summary>
    internal WaitHandle CompletionEvent => _event ?? throw new InvalidOperationException("Request uses an I/O completion port.");

    /// <summary>投递一次；立即完成时查询结果，挂起时由通知协调器调用 TryComplete。</summary>
    internal Task<int> Start(SubmitNative submit, QueryNative query)
    {
        ArgumentNullException.ThrowIfNull(submit);
        return Start(submit, InvokeSubmit, query);
    }

    internal Task<int> Start<TState>(TState state, SubmitNative<TState> submit, QueryNative query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (this)
        {
            if (_state != State.Created)
                throw new InvalidOperationException("每个异步请求只能提交一次。");
            _state = State.Submitting;
            bool success;
            int error;
            try
            {
                byte* data = _length == 0 ? (byte*)(_overlapped + 1) : (byte*)_pin.Pointer;
                success = submit(state, data, (uint)_length, _overlapped);
                error = success ? 0 : Marshal.GetLastPInvokeError();
            }
            catch (Exception exception)
            {
                // 原生入口抛异常表示调用未成功提交；委托不能在提交后再执行其他逻辑。
                Finish(0, exception);
                return Completion;
            }

            if (!success && error != NativeConstants.ERROR_IO_PENDING)
                Finish(0, new UsbException(_operation, error, _pipeId));
            else
            {
                _state = State.Pending;
                // Even an inline success queues a packet unless skip-on-success is enabled.
                // Keep OVERLAPPED and the pin alive until that packet has been consumed.
                if (success && _port is null)
                    TryComplete(query);
            }
            return Completion;
        }
    }

    // 在与完成查询相同的锁内借用指针。取消调用返回时，系统仍可能使用请求资源。
    internal bool RequestCancellation(CancelNative cancel)
    {
        lock (this)
        {
            if (_state != State.Pending)
                return false;
            if (cancel(_overlapped))
                return true;
            int error = Marshal.GetLastPInvokeError();
            if (error == NativeConstants.ERROR_NOT_FOUND)
                return false;
            throw new UsbException("CancelIoEx", error, _pipeId);
        }
    }

    /// <summary>非阻塞查询；未完成时保持全部资源，重复完成通知不重复访问原生内存。</summary>
    internal bool TryComplete(QueryNative query, bool resetEvent = false)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (this)
        {
            if (_state == State.Completed)
                return true;
            if (_state == State.Created)
                throw new InvalidOperationException("请求尚未提交。");
            if (_state == State.Submitting)
                return false; // 同线程重入通知也不能在原生提交返回前释放资源。

            // 通知协调器先复位再查询，避免查询后复位吞掉刚到达的最终完成信号。
            if (resetEvent)
                _event!.Reset();
            // 查询抛异常时不收尾：尚不能确认原生请求结束，上层必须继续协调。
            bool success = query(_overlapped, out uint count);
            int error = success ? 0 : Marshal.GetLastPInvokeError();
            if (!success && error is NativeConstants.ERROR_IO_INCOMPLETE or NativeConstants.ERROR_IO_PENDING)
                return false;

            Exception? failure = !success
                ? new UsbException("WinUsb_GetOverlappedResult", error, _pipeId)
                {
                    BytesTransferred = error == NativeConstants.ERROR_SEM_TIMEOUT && _operation == "WinUsb_ReadPipe" &&
                        count > 0 && count <= _length ? (int)count : null
                }
                : count > (uint)_length ? new InvalidDataException("异步传输完成长度超过缓冲区。") : null;
            Finish(success ? count : 0, failure);
            return true;
        }
    }

    // A successful dequeued packet supplies the actual transfer length. On errors
    // the caller still queries WinUSB to preserve partial-transfer and cancel details.
    internal void OnPortPacket(bool hasLength, uint bytes)
    {
        // Unpin may synchronously call back into user code. Keep that work off the native callback.
        if (_unpinOwner is not null)
            ThreadPool.UnsafeQueueUserWorkItem(static p => p.request.CompletePortPacket(p.hasLength, p.bytes),
                (request: this, hasLength, bytes), preferLocal: false);
        else CompletePortPacket(hasLength, bytes);
    }

    private void CompletePortPacket(bool hasLength, uint bytes)
    {
        if (!hasLength) { OnSignal(); return; }
        Exception? failure;
        TaskCompletionSource<int> source;
        lock (this)
        {
            if (_state != State.Pending) return;
            failure = bytes > (uint)_length ? new InvalidDataException("异步传输完成长度超过缓冲区。") : null;
            source = _lease ?? (TaskCompletionSource<int>)this;
            failure = Retire(failure);
            if (_lease is not null && failure is null && _retry is null)
            {
                _lease = null;
                _token = default;
                _cancellation = default;
                _cancel = null;
                _query = null;
                _cancelAccepted = false;
                ReturnPortArray();
            }
        }
        Publish(source, bytes, failure);
    }

    private void Finish(uint count, Exception? failure)
    {
        failure = Retire(failure);
        TaskCompletionSource<int> source = _lease ?? (TaskCompletionSource<int>)this;
        if (_port is not null)
        {
            // Finish also handles synchronous submission failures and exceptional
            // re-queries. Those paths hold request locks, so defer publishing.
            ThreadPool.UnsafeQueueUserWorkItem(static p => Publish(p.source, p.count, p.failure),
                (source, count, failure), preferLocal: false);
        }
        else Publish(source, count, failure);
    }

    private Exception? Retire(Exception? failure)
    {
        // Pending IOCP requests are removed by the dequeue; rejected submissions have no packet.
        if (_port is not null && _state != State.Pending) _port.Detach(_overlapped);
        _state = State.Completed;
        StopNotifications();
        try { ReleaseResources(); }
        catch (Exception exception) { failure ??= exception; }
        if (failure is UsbException { NativeErrorCode: NativeConstants.ERROR_OPERATION_ABORTED } aborted)
        {
            if (_cancelAccepted) failure = new OperationCanceledException("本次管道传输已取消。", failure, _token);
            else if (IsChangingInterface) failure = aborted.AsInterfaceChange();
        }
        OnReleased();
        return failure ?? _coordinationFailure;
    }

    private static void Publish(TaskCompletionSource<int> source, uint count, Exception? failure)
    {
        if (failure is OperationCanceledException) source.SetFromTask(FailedTask(failure));
        else if (failure is null) source.SetResult((int)count);
        else source.SetException(failure);
    }

    // 与 async 方法相同：取消任务保留原异常、令牌以及原生错误的 InnerException。
    internal static Task<int> FailedTask(Exception error)
    {
        var builder = AsyncTaskMethodBuilder<int>.Create();
        builder.SetException(error);
        return builder.Task;
    }

    // 登记过的设备请求在解除固定后退出排空计数。
    protected virtual bool IsChangingInterface => false;
    protected virtual void OnReleased() { }
    protected virtual void ReturnPortArray() { }

    private void ReleaseResources()
    {
        NativeMemory.Free(_overlapped);
        _overlapped = null;
        MemoryHandle pin = _pin;
        _pin = default;
        try { Unpin(pin); }
        finally
        {
            if (_slot is null) _event?.Dispose();
            else _slot.Return();
        }
    }

    private void Unpin(MemoryHandle pin)
    {
        if (_unpinOwner is null) pin.Dispose();
        else _unpinOwner.UnpinCustomBuffer(pin);
    }

    public void Dispose()
    {
        lock (this)
        {
            if (_state is State.Submitting or State.Pending)
                throw new InvalidOperationException("原生请求仍在途，必须确认完成后才能释放。");
            if (_state == State.Created)
                Finish(0, new ObjectDisposedException(nameof(OverlappedRequest)));
        }
    }
}
