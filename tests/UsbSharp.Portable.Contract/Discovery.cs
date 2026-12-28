// Review prototype only. No changes to UsbDeviceInfo or its positional constructor.
namespace UsbSharp.Discovery;

public static class UsbDiscovery
{
    public static IReadOnlyList<UsbDeviceMatch> Find(ushort vendorId, ushort productId)
    {
#if WINDOWS
        return UsbDeviceEnumerator.Enumerate(vendorId, productId)
            .Select(info => new UsbDeviceMatch(info.DevicePath, vendorId, productId, info.Open)).ToArray();
#else
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("This test target exercises Linux only.");
        return Linux.UsbfsDeviceInfo.Find(vendorId, productId)
            .Select(info => new UsbDeviceMatch(info.Node, vendorId, productId, () => UsbDevice.OpenMatch(info))).ToArray();
#endif
    }
}

public sealed class UsbDeviceMatch
{
    private readonly Func<UsbDevice> open;

    internal UsbDeviceMatch(string path, ushort vendor, ushort product, Func<UsbDevice> open)
        => (DevicePath, VendorId, ProductId, this.open) = (path, vendor, product, open);

    public string DevicePath { get; }
    public ushort VendorId { get; }
    public ushort ProductId { get; }

    public UsbDevice Open()
    {
        var device = open();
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
