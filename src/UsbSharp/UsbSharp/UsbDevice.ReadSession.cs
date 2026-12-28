using UsbSharp.Interop;
using UsbSharp.Transfers;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

sealed partial class UsbDevice
{
    /// <summary>独占一个 Bulk 或 Interrupt IN 端点。首次有效领取时启动预读。</summary>
    /// <param name="endpoint">本设备当前设置的输入端点。</param>
    /// <param name="blockSize">每块容量，单位为字节。全部块合计最多 64 MiB。</param>
    /// <param name="depth">预读块数，范围为 1 到 4。</param>
    /// <exception cref="ArgumentException">端点为空、来自其他会话或方向错误。</exception>
    /// <exception cref="ArgumentOutOfRangeException">容量、深度或 RAW_IO 块长无效。</exception>
    /// <exception cref="InvalidOperationException">端点过期、正在维护或正在读取。</exception>
    /// <exception cref="NotSupportedException">端点类型不支持。</exception>
    /// <exception cref="ObjectDisposedException">设备已经关闭。</exception>
    public unsafe UsbReadSession OpenReadSession(UsbEndpoint endpoint, int blockSize, int depth)
        => OpenReadSessionCore(endpoint, blockSize, depth, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
            WinUsbNative.WinUsb_ReadPipe, _queryAsyncResult, _cancelAsyncRequest);

    internal unsafe UsbReadSession OpenReadSessionCore(UsbEndpoint endpoint, int blockSize, int depth,
        GetCurrentSetting current, PipeTransferNative read, OverlappedRequest.QueryNative query, OverlappedRequest.CancelNative cancel)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, 4);
        if (blockSize <= 0 || (long)blockSize * depth > 64L * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(blockSize));
        lock (_lifecycleSync)
        {
            var state = ValidatePipeEndpointLocked(endpoint, true, current);
            byte pipe = endpoint.PipeId;
            state.CheckReader(pipe);
            lock (_requestSync)
                if (state.ActivePipes.ContainsKey(pipe)) throw new InvalidOperationException("此端点有在途读取。");
            ValidateRawReadLocked(state, endpoint, blockSize);
            state.Readers ??= [];
            state.Readers.EnsureCapacity(state.Readers.Count + 1);
            var reader = new UsbReadSession(_lifecycleSync, pipe, blockSize, depth,
                (data, length, ov) => read(state.Handle, pipe, data, length, null, ov), query, cancel,
                () => state.Readers.Remove(pipe));
            state.Readers.Add(pipe, reader);
            return reader;
        }
    }

    // 由 BeginClose 持有设备锁调用。子会话同步封住投递，原生终态在锁外等待。
    private Task[]? CloseReadersLocked()
    {
        List<UsbReadSession>? readers = null;
        Collect(_initialState);
        if (_associated is not null) foreach (var state in _associated.Values) Collect(state);
        return readers?.Select(r => r.DisposeAsync().AsTask()).ToArray();

        void Collect(InterfaceState state)
        {
            if (state.Readers is { Count: > 0 }) (readers ??= []).AddRange(state.Readers.Values);
        }
    }
}
