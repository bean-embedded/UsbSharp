using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using UsbSharp.Interop;

namespace UsbSharp;

public sealed partial class UsbDevice
{
    internal delegate bool SetSettingNative(nint handle, byte settingNumber);
    internal delegate bool AbortPipeNative(nint handle, byte pipeId);
    private int _activeSettingChanges; // 由 _requestSync 保护，设备关闭也要等待切换收尾。

    private sealed class InterfaceState(nint handle)
    {
        internal readonly nint Handle = handle;
        internal UsbInterface? View;
        // _lifecycleSync 保护设置变更和端点快照。
        internal readonly Dictionary<byte, uint?> RawReadLimits = [];
        internal long Generation;
        internal bool Changing;
        // _requestSync 保护每条管道的在途计数和本接口的排空信号。
        internal readonly Dictionary<byte, int> ActivePipes = [];
        internal TaskCompletionSource? Drained;

        internal void CheckAvailable()
        {
            if (Changing) throw new InvalidOperationException("接口设置正在切换。");
        }

        internal void CheckEndpoint(UsbEndpoint endpoint)
        {
            CheckAvailable();
            if (endpoint.Generation != Generation)
                throw new InvalidOperationException("端点快照已失效，请重新查询该接口的端点。");
        }
    }

    /// <summary>切换初始接口的 bAlternateSetting 值。完成后请重新查询该接口的端点。</summary>
    public Task SetAlternateSettingAsync(byte settingNumber)
        => SetAlternateSettingCore(null, settingNumber, WinUsbNative.WinUsb_SetCurrentAlternateSetting,
            WinUsbNative.WinUsb_AbortPipe);

    internal async Task SetAlternateSettingCore(byte? associatedIndex, byte settingNumber,
        SetSettingNative set, AbortPipeNative abort)
    {
        InterfaceState state;
        byte[] pipes;
        Task drained;
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            state = GetInterfaceStateLocked(associatedIndex);
            state.CheckAvailable();
            lock (_requestSync)
            {
                pipes = [.. state.ActivePipes.Keys];
                state.Drained = pipes.Length == 0 ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = state.Drained?.Task ?? Task.CompletedTask;
                _activeSettingChanges++;
            }
            state.RawReadLimits.Clear();
            state.Generation++;
            state.Changing = true;
        }

        try
        {
            // 两个 WinUSB 入口都是同步调用。在池线程执行，调用方可继续处理设备事件。
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            Exception? failure = null;
            foreach (byte pipe in pipes)
            {
                try
                {
                    if (!abort(state.Handle, pipe))
                        throw new UsbException("WinUsb_AbortPipe", Marshal.GetLastPInvokeError(), pipe);
                }
                catch (Exception error) { failure ??= error; }
            }
            await drained.ConfigureAwait(false);
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();

            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
            }
            // 至此设置调用已接纳。即使随后关闭，会话也会等本次切换退出才释放句柄。
            if (!set(state.Handle, settingNumber))
                throw new UsbException("WinUsb_SetCurrentAlternateSetting", Marshal.GetLastPInvokeError());
        }
        finally
        {
            lock (_lifecycleSync)
            {
                lock (_requestSync)
                {
                    state.Drained = null;
                    _activeSettingChanges--;
                    SignalDeviceDrainedLocked();
                }
                state.Changing = false;
            }
        }
    }

    private void SignalDeviceDrainedLocked()
    {
        if (_activeRequests == 0 && _activeSettingChanges == 0)
            _requestsDrained?.TrySetResult();
    }
}
