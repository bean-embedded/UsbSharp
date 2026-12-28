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
    internal delegate bool SetSettingNative(nint handle, byte settingNumber);
    internal delegate bool AbortPipeNative(nint handle, byte pipeId);
    private int _activeMaintenance; // 由 _requestSync 保护，设备关闭也要等待切换收尾。

    // 仅实验入口提供活动描述符；按 bInterfaceNumber 映射到唯一的 bAlternateSetting。
    private byte?[]? _singleAlternates;
    private bool _countAlternateQueries;
    private long _alternateQueries;

    internal void ConfigureAlternateQueryExperiment(Descriptors.UsbConfigurationDescriptor? active, bool count)
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (_asyncEvents is not null || _singleAlternates is not null)
                throw new InvalidOperationException("请在首次管道传输前配置实验。");
            if (active is not null)
            {
                var settings = new byte?[256];
                foreach (var group in active.Interfaces)
                    if (group.AlternateSettings is [var only]) settings[group.InterfaceNumber] = only.AlternateSetting;
                _singleAlternates = settings;
            }
            _countAlternateQueries = count;
        }
    }

    internal long ReadAlternateQueryCount() { lock (_lifecycleSync) return _alternateQueries; }

    private sealed class InterfaceState(nint handle)
    {
        internal readonly nint Handle = handle;
        internal UsbInterface? View;
        // _lifecycleSync 保护设置变更和端点快照。
        // 字典写入时同时持有生命周期锁和计数锁，完成线程只在计数锁内读取。
        internal readonly Dictionary<byte, PipeRecovery> Recoveries = [];
        internal readonly Dictionary<byte, uint?> RawReadLimits = [];
        internal Dictionary<byte, UsbReadSession>? Readers;
        internal void CheckReader(byte pipe)
        {
            if (Readers?.ContainsKey(pipe) == true) throw new InvalidOperationException("此端点由持续读取会话独占。");
        }
        internal long Generation;
        internal long ConfirmedGeneration = -1;
        internal bool Changing;
        // _requestSync 保护每条管道的在途计数和本接口的排空信号。
        internal readonly Dictionary<byte, int> ActivePipes = [];
        internal PortArrayRequest?[]? IdlePortRequests;
        internal int ActiveControls;
        internal TaskCompletionSource? Drained;

        internal void CheckAvailable()
        {
            if (Changing) throw new InvalidOperationException("接口设置正在切换。");
        }

        internal void CheckEndpoint(UsbEndpoint endpoint, bool allowRecovery = false)
        {
            CheckAvailable();
            if (endpoint.Generation != Generation)
                throw new InvalidOperationException("端点快照已失效，请重新查询该接口的端点。");
            if (Recoveries.TryGetValue(endpoint.PipeId, out var recovery))
            {
                if (recovery.Busy) throw new InvalidOperationException("管道正在执行维护操作。");
                if (recovery.NeedsReset && !allowRecovery)
                    throw new InvalidOperationException("管道维护失败，请重试 RecoverPipeAsync。");
            }
        }
    }

    /// <summary>切换初始接口的 bAlternateSetting 值。完成后请重新查询该接口的端点。</summary>
    public Task SetAlternateSettingAsync(byte settingNumber)
        => SetAlternateSettingCore(null, settingNumber, WinUsbNative.WinUsb_SetCurrentAlternateSetting,
            WinUsbNative.WinUsb_AbortPipe);

    internal async Task SetAlternateSettingCore(byte? associatedIndex, byte settingNumber,
        SetSettingNative set, AbortPipeNative abort, CancellationToken token = default)
    {
        InterfaceState state;
        byte[] pipes;
        Task drained;
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            token.ThrowIfCancellationRequested();
            state = GetInterfaceStateLocked(associatedIndex);
            state.CheckAvailable();
            if (state.Readers is { Count: > 0 }) throw new InvalidOperationException("请先关闭接口上的读取会话。");
            if (state.Recoveries.Values.Any(r => r.Busy))
                throw new InvalidOperationException("请等待接口的管道维护结束后再切换设置。");
            lock (_requestSync)
            {
                pipes = [.. state.ActivePipes.Keys];
                state.Drained = pipes.Length == 0 && state.ActiveControls == 0 ? null : new(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = state.Drained?.Task ?? Task.CompletedTask;
                _activeMaintenance++;
            }
            state.RawReadLimits.Clear();
            state.Generation++;
            Volatile.Write(ref state.Changing, true);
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
            token.ThrowIfCancellationRequested();
            if (!set(state.Handle, settingNumber))
                throw new UsbException("WinUsb_SetCurrentAlternateSetting", Marshal.GetLastPInvokeError());
            lock (_lifecycleSync)
            lock (_requestSync)
                state.Recoveries.Clear();
        }
        finally
        {
            lock (_lifecycleSync)
            {
                lock (_requestSync)
                {
                    state.Drained = null;
                    _activeMaintenance--;
                    SignalDeviceDrainedLocked();
                }
                Volatile.Write(ref state.Changing, false);
            }
        }
    }

    private void SignalDeviceDrainedLocked()
    {
        if (_activeRequests == 0 && _activeMaintenance == 0)
            _requestsDrained?.TrySetResult();
    }
}
