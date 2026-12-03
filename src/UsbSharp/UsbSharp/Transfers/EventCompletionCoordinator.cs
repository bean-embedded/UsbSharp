using System.Runtime.ExceptionServices;
using UsbSharp.Interop;

namespace UsbSharp.Transfers;

/// <summary>事件后端的单请求等待协调；文件和接口句柄仍由调用方持有至返回 Task 完成。</summary>
internal static class EventCompletionCoordinator
{
    // 仅替换等待注册边界；回调只设置托管信号，不访问请求、事件或原生指针。
    internal delegate RegisteredWaitHandle RegisterWait(WaitHandle handle, WaitOrTimerCallback callback, object state);

    internal static unsafe Task<int> RunAsync(ReadOnlyMemory<byte> buffer, string operation,
        OverlappedRequest.SubmitNative submit, OverlappedRequest.QueryNative query,
        byte? pipeId = null, RegisterWait? registerWait = null,
        CancellationToken cancellationToken = default, OverlappedRequest.CancelNative? cancel = null, UsbDevice? owner = null)
    {
        ArgumentNullException.ThrowIfNull(submit);
        return RunAsync(buffer, operation, submit, OverlappedRequest.InvokeSubmit, query, pipeId, registerWait, cancellationToken, cancel, owner);
    }

    internal static async Task<int> RunAsync<TState>(ReadOnlyMemory<byte> buffer, string operation,
        TState state, OverlappedRequest.SubmitNative<TState> submit, OverlappedRequest.QueryNative query,
        byte? pipeId, RegisterWait? registerWait, CancellationToken cancellationToken,
        OverlappedRequest.CancelNative? cancel, UsbDevice? owner)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (cancellationToken.CanBeCanceled)
            ArgumentNullException.ThrowIfNull(cancel);
        cancellationToken.ThrowIfCancellationRequested();
        registerWait ??= Register;
        var request = new OverlappedRequest(buffer, operation, pipeId, owner);
        SignalWait? wait = null;
        Exception? coordinationFailure = null;
        CancellationToken waitToken = cancellationToken;
        bool cancelAccepted = false;
        try
        {
            // 注册失败发生在投递前，此时可以安全释放；快速完成也不会丢失通知。
            wait = new SignalWait(request.CompletionEvent, registerWait);
            try { _ = request.Start(state, submit, query); }
            catch (Exception exception)
            {
                // 立即完成后的查询也可能抛异常；原生已接受，必须继续确认终态。
                coordinationFailure = exception;
                wait.Dispose();
                wait = null;
            }

            while (!request.Completion.IsCompleted)
            {
                if (waitToken.IsCancellationRequested)
                {
                    // 仅提交一次定向取消。之后继续等待原有事件并查询最终结果。
                    waitToken = CancellationToken.None;
                    try { cancelAccepted = request.RequestCancellation(cancel!); }
                    catch (Exception exception) { coordinationFailure ??= exception; }
                }

                // 正常路径由事件唤醒，只有等待注册或查询异常时才退回延迟查询。
                Task signal = wait?.Signal ?? Task.Delay(10);
                try { await signal.WaitAsync(waitToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
                {
                    continue; // 保留原等待注册，下一轮在协调器内发起取消。
                }
                wait?.Dispose();
                wait = null;

                try
                {
                    if (request.TryComplete(query, resetEvent: true))
                        break;
                }
                catch (Exception exception)
                {
                    coordinationFailure ??= exception;
                    continue; // 无法确认结束，保持固定内存并在下一轮重试查询。
                }

                try { wait = new SignalWait(request.CompletionEvent, registerWait); }
                catch (Exception exception) { coordinationFailure ??= exception; }
            }

            // 原生错误优先；原生成功时仍向调用方报告本次等待协调发生的异常。
            int count;
            try { count = await request.Completion.ConfigureAwait(false); }
            catch (UsbException failure) when (cancelAccepted && failure.NativeErrorCode == NativeConstants.ERROR_OPERATION_ABORTED)
            {
                throw new OperationCanceledException("本次管道传输已取消。", failure, cancellationToken);
            }
            if (coordinationFailure is not null)
                ExceptionDispatchInfo.Capture(coordinationFailure).Throw();
            return count;
        }
        finally
        {
            wait?.Dispose();
            request.Dispose();
            // 投递前注册失败时，Dispose 产生的内部 Task 异常也要被观察。
            if (request.Completion.IsFaulted)
                _ = request.Completion.Exception;
        }
    }

    private static RegisteredWaitHandle Register(WaitHandle handle, WaitOrTimerCallback callback, object state)
        => ThreadPool.UnsafeRegisterWaitForSingleObject(handle, callback, state, Timeout.Infinite,
            executeOnlyOnce: true);

    private sealed class SignalWait : IDisposable
    {
        private readonly TaskCompletionSource<bool> _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RegisteredWaitHandle _registration;

        internal SignalWait(WaitHandle handle, RegisterWait register)
        {
            _registration = register(handle,
                static (state, _) => ((TaskCompletionSource<bool>)state!).TrySetResult(true), _signal);
        }

        internal Task Signal => _signal.Task;

        // 已排队回调仍可能执行，但只访问独立的 TCS，所以无需阻塞等待回调退出。
        public void Dispose() => _registration.Unregister(null);
    }
}
