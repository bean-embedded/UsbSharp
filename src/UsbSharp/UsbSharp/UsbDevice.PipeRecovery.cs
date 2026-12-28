using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using UsbSharp.Interop;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

sealed partial class UsbDevice
{
    private sealed class PipeRecovery
    {
        internal bool Busy = true, NeedsReset;
        internal TaskCompletionSource? Drained;
    }

    /// <summary>中止指定管道上已投递的请求，等待其收尾。各请求分别报告传输结果。</summary>
    public Task AbortPipeAsync(UsbEndpoint endpoint) => MaintainPipeCore(endpoint, reset: false, flush: false,
        WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_AbortPipe,
        WinUsbNative.WinUsb_ResetPipe, WinUsbNative.WinUsb_FlushPipe);

    /// <summary>中止并排空指定管道，复位数据切换位并清除 STALL。可显式丢弃 IN 管道缓存。</summary>
    public Task RecoverPipeAsync(UsbEndpoint endpoint, bool flushBufferedInput = false)
        => MaintainPipeCore(endpoint, reset: true, flush: flushBufferedInput,
            WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_AbortPipe,
            WinUsbNative.WinUsb_ResetPipe, WinUsbNative.WinUsb_FlushPipe);

    internal async Task MaintainPipeCore(UsbEndpoint endpoint, bool reset, bool flush, GetCurrentSetting current,
        AbortPipeNative abortPipe, AbortPipeNative resetPipe, AbortPipeNative flushPipe)
    {
        InterfaceState state;
        var recovery = new PipeRecovery();
        lock (_lifecycleSync)
        {
            state = ValidatePipeEndpointLocked(endpoint, flush ? true : null, current, allowRecovery: reset);
            state.CheckReader(endpoint.PipeId);
            lock (_requestSync)
            {
                if (state.ActivePipes.ContainsKey(endpoint.PipeId))
                    recovery.Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
                state.RawReadLimits.Remove(endpoint.PipeId);
                state.Recoveries[endpoint.PipeId] = recovery;
                _activeMaintenance++;
            }
        }

        bool succeeded = false;
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            if (recovery.Drained is { } signal)
            {
                // 即使中止调用失败也要保留原错误，等已接纳的请求退出。
                Exception? failure = null;
                try { Run(abortPipe, "WinUsb_AbortPipe"); }
                catch (Exception error) { failure = error; }
                await signal.Task.ConfigureAwait(false);
                if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
            }
            if (reset) RunWhileOpen(resetPipe, "WinUsb_ResetPipe");
            if (flush) RunWhileOpen(flushPipe, "WinUsb_FlushPipe");
            succeeded = true;
        }
        finally
        {
            lock (_lifecycleSync)
            lock (_requestSync)
            {
                recovery.Drained = null;
                recovery.NeedsReset = !succeeded;
                recovery.Busy = false;
                _activeMaintenance--;
                SignalDeviceDrainedLocked();
            }
        }

        void Run(AbortPipeNative operation, string name)
        {
            if (!operation(state.Handle, endpoint.PipeId))
                throw new UsbException(name, Marshal.GetLastPInvokeError(), endpoint.PipeId);
        }

        void RunWhileOpen(AbortPipeNative operation, string name)
        {
            // 与关闭协调原生调用的接纳；接纳后由维护计数保持句柄有效。
            lock (_lifecycleSync) ObjectDisposedException.ThrowIf(IsDisposed, this);
            Run(operation, name);
        }
    }
}
