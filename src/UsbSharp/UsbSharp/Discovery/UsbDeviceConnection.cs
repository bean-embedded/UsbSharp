namespace UsbSharp.Discovery;

/// <summary>跟踪一次监听中的一个接口路径，持有当前连接的 WinUSB 会话。</summary>
/// <remarks>每次重新启动 WatchAsync 都应创建新的实例，因为连接编号会重新计数。</remarks>
public sealed class UsbDeviceConnection : IAsyncDisposable
{
    private readonly UsbDeviceInfo _target;
    private readonly Func<string, UsbDevice> _open;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UsbDevice? _device;
    private long _generation;
    private bool _removed;
    private bool _disposed;

    /// <summary>按目标接口路径跟踪一次监听中的连接。</summary>
    public UsbDeviceConnection(UsbDeviceInfo target) : this(target, UsbDevice.Open) { }

    internal UsbDeviceConnection(UsbDeviceInfo target, Func<string, UsbDevice> open)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(target.DevicePath);
        _target = target;
        _open = open;
    }

    /// <summary>按监听顺序传入通知。仅在新打开会话时返回设备，其余返回 null。</summary>
    /// <remarks>会话由本对象释放。Removed 或 Invalidated 会等待对应会话的在途请求结束。
    /// 打开失败会抛出原异常，可用同一到达通知重试，直至该连接被移除。</remarks>
    public async ValueTask<UsbDevice?> ApplyAsync(UsbDeviceChange change)
    {
        ArgumentNullException.ThrowIfNull(change);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (change.Device.InterfaceClassGuid != _target.InterfaceClassGuid ||
                !StringComparer.OrdinalIgnoreCase.Equals(change.Device.DevicePath, _target.DevicePath) ||
                change.Generation < _generation)
                return null;

            bool removing = change.Kind switch
            {
                UsbDeviceChangeKind.Removed or UsbDeviceChangeKind.Invalidated => true,
                UsbDeviceChangeKind.Present or UsbDeviceChangeKind.Arrived => false,
                _ => throw new ArgumentOutOfRangeException(nameof(change))
            };
            if (removing || change.Generation > _generation)
            {
                _generation = change.Generation;
                _removed = removing;
                await CloseCurrentAsync().ConfigureAwait(false);
            }
            if (_removed || _device is not null) return null;
            return _device = _open(change.Device.DevicePath);
        }
        finally { _gate.Release(); }
    }

    /// <summary>关闭并排空当前连接。</summary>
    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await CloseCurrentAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    private async ValueTask CloseCurrentAsync()
    {
        var device = _device;
        _device = null;
        if (device is not null) await device.DisposeAsync().ConfigureAwait(false);
    }
}
