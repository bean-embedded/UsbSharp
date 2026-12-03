using UsbSharp;
using UsbSharp.Discovery;

internal static class Usb2CanFdBoard
{
    internal static readonly Guid CurrentClass = new("cdb3b5ad-293b-4663-aa36-1aae46463776");
    internal static readonly Guid LegacyClass = new("1d4b2365-4749-48ea-b38a-7c6fdddd7e26");

    internal static UsbDeviceInfo FindSingle()
    {
        var devices = UsbDeviceEnumerator.Enumerate(CurrentClass).Concat(UsbDeviceEnumerator.Enumerate(LegacyClass)).ToArray();
        if (devices.Length != 1) throw new IOException($"需要一个 USB2CANFD-S 接口，当前找到 {devices.Length} 个。");
        return devices[0];
    }
}
