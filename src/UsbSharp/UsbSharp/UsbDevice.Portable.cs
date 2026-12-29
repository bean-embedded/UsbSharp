#if !WINDOWS
using UsbSharp.Descriptors;
using UsbSharp.Linux;

namespace UsbSharp;

/// <summary>拥有一个 WinUSB 或 Linux usbfs 会话。使用 UsbDiscovery.Find 获取可打开的快照。</summary>
public sealed partial class UsbDevice : IDisposable, IAsyncDisposable
{
    private readonly WinUsb.UsbDevice? windows;
    private readonly UsbfsSession? linux;

    private UsbDevice(WinUsb.UsbDevice windows) => (this.windows, DevicePath) = (windows, windows.DevicePath);
    private UsbDevice(UsbfsSession linux, string path) => (this.linux, DevicePath) = (linux, path);

    internal static UsbDevice OpenWindows(string path) => new(WinUsb.UsbDevice.Open(path));
    internal static UsbDevice OpenLinux(UsbfsDeviceInfo match) => new(UsbfsSession.Open(match), match.Node);

    internal UsbfsCompletionSignal EnableCompletionSignal() =>
        (linux ?? throw new PlatformNotSupportedException()).EnableCompletionSignal();

    internal void RunInline(Action<UsbfsUrbQueue> consume) =>
        (linux ?? throw new PlatformNotSupportedException()).RunInline(consume);

    /// <summary>本次打开的路径，重新连接后可能变化。</summary>
    public string DevicePath { get; }

    /// <summary>会话是否已停止接纳操作。</summary>
    public bool IsDisposed => windows?.IsDisposed ?? linux!.IsDisposed;

    /// <summary>读取设备描述符。Linux 返回打开时核验的不可变快照。</summary>
    public UsbDeviceDescriptor ReadDeviceDescriptor()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return windows?.ReadDeviceDescriptor() ?? linux!.Descriptor;
    }

    /// <summary>读取活动配置，未配置时返回空。请在启动异步 I/O 前查询。</summary>
    public UsbConfigurationDescriptor? ReadActiveConfiguration() =>
        windows is not null ? windows.ReadActiveConfiguration() : linux!.ActiveConfiguration();

    /// <summary>按 bInterfaceNumber 声明接口。请在首次异步 I/O 前选好全部接口。</summary>
    /// <remarks>同一会话重复调用返回同一对象。不自动解绑驱动，设备关闭时释放。</remarks>
    public UsbClaimedInterface ClaimInterface(byte interfaceNumber)
        => windows is not null ? windows.ClaimInterface(interfaceNumber) : linux!.ClaimView(interfaceNumber);

    /// <summary>读取本会话的 Bulk 或 Interrupt IN 端点。</summary>
    public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer) => ReadAsync(endpoint, buffer, default);

    /// <summary>读取实际字节数。取消后也须等待原始任务结束才能复用缓冲区。</summary>
    public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer, CancellationToken cancellationToken)
        => windows is not null ? windows.ReadAsync(endpoint, buffer, cancellationToken)
            : TransferLinux(endpoint, buffer, true, cancellationToken);

    /// <summary>写入本会话的 Bulk 或 Interrupt OUT 端点。</summary>
    public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer) => WriteAsync(endpoint, buffer, default);

    /// <summary>返回实际写入长度，短写不自动补发。原始任务结束前保持缓冲区不变。</summary>
    public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        => windows is not null ? windows.WriteAsync(endpoint, buffer, cancellationToken)
            : TransferLinux(endpoint, buffer, false, cancellationToken);

    private Task<int> TransferLinux(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, bool input, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
        ValidateLinuxEndpoint(endpoint, input);
        return linux!.TransferMemoryAsync(endpoint.InterfaceNumber, endpoint.LinuxDescriptor!, buffer, -1, token);
    }

    private void ValidateLinuxEndpoint(UsbEndpoint endpoint, bool input)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (linux is null || !ReferenceEquals(endpoint.SessionToken, linux.Identity) || endpoint.LinuxDescriptor is null)
            throw new ArgumentException("Endpoint belongs to another device session.", nameof(endpoint));
        if (endpoint.IsIn != input || endpoint.Number == 0 || (endpoint.PipeId & 0x70) != 0)
            throw new ArgumentException("Invalid endpoint direction or address.", nameof(endpoint));
    }

    // Internal array-only study. Never turn a read-only view into a writable IN buffer.
    internal UsbfsReceipt ReadReceipt(UsbfsResultSlot slot, UsbEndpoint endpoint, Memory<byte> buffer, CancellationToken token)
    {
        ValidateLinuxEndpoint(endpoint, true);
        return linux!.TransferReceipt(slot, endpoint.InterfaceNumber, endpoint.LinuxDescriptor!, buffer, token);
    }

    internal UsbfsReceipt WriteReceipt(UsbfsResultSlot slot, UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        ValidateLinuxEndpoint(endpoint, false);
        return linux!.TransferReceipt(slot, endpoint.InterfaceNumber, endpoint.LinuxDescriptor!, buffer, token);
    }

    /// <summary>从默认控制端点读取应答，跨平台接收区最多 4096 字节。</summary>
    public Task<int> ControlReadAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request,
        ushort value, ushort index, Memory<byte> buffer, CancellationToken cancellationToken = default)
        => windows is not null ? windows.ControlReadAsync(type, recipient, request, value, index, buffer, cancellationToken)
            : ControlLinux(type, recipient, true, request, value, index, buffer, cancellationToken);

    /// <summary>向默认控制端点写入请求，跨平台数据阶段最多 4096 字节。</summary>
    public Task<int> ControlWriteAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request,
        ushort value, ushort index, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => windows is not null ? windows.ControlWriteAsync(type, recipient, request, value, index, buffer, cancellationToken)
            : ControlLinux(type, recipient, false, request, value, index, buffer, cancellationToken);

    private Task<int> ControlLinux(UsbRequestType type, UsbRequestRecipient recipient, bool input,
        byte request, ushort value, ushort index, ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
        if (type > UsbRequestType.Vendor) throw new ArgumentOutOfRangeException(nameof(type));
        if (recipient > UsbRequestRecipient.Other) throw new ArgumentOutOfRangeException(nameof(recipient));
        if (buffer.Length > 4096) throw new ArgumentOutOfRangeException(nameof(buffer));
        byte kind = (byte)((input ? 0x80 : 0) | ((int)type << 5) | (int)recipient);
        return linux!.ControlMemoryAsync(kind, request, value, index, buffer, -1, token);
    }

    /// <summary>取消并排空传输，释放会话声明的接口和设备。</summary>
    public void Dispose()
    {
        if (windows is not null) windows.Dispose();
        else linux!.Dispose();
    }

    /// <summary>异步排空所有已接纳的传输并释放设备。</summary>
    public ValueTask DisposeAsync() => windows is not null ? windows.DisposeAsync() : linux!.DisposeAsync();
}
#endif
