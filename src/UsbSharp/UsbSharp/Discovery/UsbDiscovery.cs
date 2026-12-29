#if WINDOWS
using WindowsEnumerator = UsbSharp.Discovery.UsbDeviceEnumerator;
#else
using WindowsEnumerator = UsbSharp.WinUsb.Discovery.UsbDeviceEnumerator;
#endif

namespace UsbSharp.Discovery;

/// <summary>按 USB 厂商和产品 ID 查找可用的设备快照。</summary>
public static class UsbDiscovery
{
    /// <summary>返回匹配的 WinUSB 功能或 Linux usbfs 节点。无匹配时返回空列表。</summary>
    public static IReadOnlyList<UsbDeviceMatch> Find(ushort vendorId, ushort productId)
    {
        if (OperatingSystem.IsWindows())
            return WindowsEnumerator.Enumerate(vendorId, productId)
                .Select(info => new UsbDeviceMatch(info.DevicePath, vendorId, productId)).ToArray();
#if !WINDOWS
        if (OperatingSystem.IsLinux() && System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture ==
            System.Runtime.InteropServices.Architecture.X64)
            return Linux.UsbfsDeviceInfo.Find(vendorId, productId)
                .Select(info => new UsbDeviceMatch(info.Node, vendorId, productId, info.Topology)).ToArray();
#endif
        throw new PlatformNotSupportedException("This build requires Windows or Linux x64.");
    }
}

/// <summary>枚举快照，不保留句柄。拔插后必须重新枚举，路径不代表永久身份。</summary>
public sealed class UsbDeviceMatch
{
    private readonly string? topology;
    internal UsbDeviceMatch(string path, ushort vendor, ushort product, string? topology = null)
        => (DevicePath, VendorId, ProductId, this.topology) = (path, vendor, product, topology);

    /// <summary>本次发现的 WinUSB 路径或 usbfs 节点。</summary>
    public string DevicePath { get; }
    /// <summary>厂商 ID。</summary>
    public ushort VendorId { get; }
    /// <summary>产品 ID。</summary>
    public ushort ProductId { get; }

    /// <summary>打开独立会话并复核 VID/PID。由调用方释放会话。</summary>
    /// <exception cref="UsbException">设备已移除或系统拒绝访问。</exception>
    public UsbDevice Open()
    {
#if WINDOWS
        var device = UsbDevice.Open(DevicePath);
#else
        if (topology is not null)
            return UsbDevice.OpenLinux(new(DevicePath, topology, VendorId, ProductId));
        var device = UsbDevice.OpenWindows(DevicePath);
#endif
        try
        {
            var descriptor = device.ReadDeviceDescriptor();
            if (descriptor.VendorId != VendorId || descriptor.ProductId != ProductId)
                throw new IOException("The selected USB device has changed.");
            return device;
        }
        catch { device.Dispose(); throw; }
    }
}
