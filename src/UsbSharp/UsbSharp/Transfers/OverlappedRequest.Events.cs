namespace UsbSharp.Transfers;

internal unsafe partial class OverlappedRequest
{
    internal delegate RegisteredWaitHandle RegisterWait(WaitHandle handle, WaitOrTimerCallback callback, object state);

    private QueryNative? _query;
    private CancelNative? _cancel;
    private RegisterWait? _register;
    private RegisteredWaitHandle? _wait;
    private CancellationTokenRegistration _cancellation;
    private CancellationToken _token;
    private bool _cancelAccepted;
    private Timer? _retry;
    private Exception? _coordinationFailure;

    internal static Task<int> RunAsync(ReadOnlyMemory<byte> buffer, string operation, SubmitNative submit,
        QueryNative query, byte? pipeId = null, RegisterWait? registerWait = null,
        CancellationToken cancellationToken = default, CancelNative? cancel = null)
    {
        if (cancellationToken.IsCancellationRequested) return System.Threading.Tasks.Task.FromCanceled<int>(cancellationToken);
        return new OverlappedRequest(buffer, operation, pipeId)
            .StartWithNotifications(submit, InvokeSubmit, query, registerWait, cancellationToken, cancel);
    }

    internal Task<int> StartWithNotifications<T>(T state, SubmitNative<T> submit, QueryNative query,
        RegisterWait? registerWait, CancellationToken token, CancelNative? cancel)
    {
        lock (this)
        {
            _query = query;
            _register = registerWait ?? RegisterOnce;
            _token = token;
            _cancel = cancel;
            try
            {
                // 先注册后投递。注册或 Pin 期间的取消不应启动新的原生 I/O。
                if (_port is not null) _port.Attach(_overlapped, this);
                else if (_slot is null) Arm();
                else _slot.Attach(this);
                token.ThrowIfCancellationRequested();
                if (token.CanBeCanceled)
                    _cancellation = _lease is { } operation
                        ? token.UnsafeRegister(static state => ((PortOperation)state!).QueueCancellation(), operation)
                        : token.UnsafeRegister(static state =>
                        ThreadPool.UnsafeQueueUserWorkItem(static request => request.CancelPending(),
                            (OverlappedRequest)state!, preferLocal: false), this);
                Start(state, submit, query);
            }
            catch (Exception ex)
            {
                if (_state == State.Pending) PollAfterFailure(ex);
                else Finish(0, ex);
            }
            return Completion;
        }
    }

    private static RegisteredWaitHandle RegisterOnce(WaitHandle handle, WaitOrTimerCallback callback, object state)
        => ThreadPool.UnsafeRegisterWaitForSingleObject(handle, callback, state, Timeout.Infinite, executeOnlyOnce: true);

    private void Arm() => _wait = _register!(CompletionEvent, static (state, _) =>
    {
        var request = (OverlappedRequest)state!;
        // 测试注册器可以同步送达通知。先退出注册和提交临界区，再检查原生状态。
        if (Monitor.IsEntered(request))
            ThreadPool.UnsafeQueueUserWorkItem(static r => r.OnSignal(), request, preferLocal: false);
        else request.OnSignal();
    }, this);

    internal void OnSignal()
    {
        lock (this)
        {
            // Unregister(null) 不等待已排队回调。只有 Pending 状态允许访问原生指针。
            if (_state != State.Pending) return;
            _wait?.Unregister(null);
            _wait = null;
            try
            {
                // 槽复用后，旧通知也可能唤醒新请求。非阻塞查询确认终态，
                // 新请求尚未完成时，其常驻等待会继续接收下一次信号。
                if (TryComplete(_query!, resetEvent: _slot is null && _port is null)) return;
                if (_retry is not null) _retry.Change(10, Timeout.Infinite);
                else if (_port is not null) RetryQuery();
                else if (_slot is null) Arm();
            }
            catch (Exception ex) { PollAfterFailure(ex); }
        }
    }

    private void CancelPending()
    {
        lock (this)
        {
            if (_state != State.Pending) return;
            try { _cancelAccepted = RequestCancellation(_cancel!); }
            catch (Exception ex) { _coordinationFailure ??= ex; }
        }
    }

    private void PollAfterFailure(Exception failure)
    {
        // 已投递的请求必须得到原生终态才可解除固定。仅在查询或重新注册异常后才轮询。
        _coordinationFailure ??= failure;
        RetryQuery();
    }

    private void RetryQuery()
    {
        _retry ??= new Timer(static state => ((OverlappedRequest)state!).OnSignal(), this, Timeout.Infinite, Timeout.Infinite);
        _retry.Change(10, Timeout.Infinite);
    }

    private void StopNotifications()
    {
        _wait?.Unregister(null);
        _cancellation.Unregister();
        _retry?.Dispose();
    }
}
