using UsbSharp;
using UsbSharp.Discovery;

internal static class DeviceInspection
{
    internal static async Task InspectAsync(UsbDeviceInfo info, UsbDevice device)
    {
        var identity = device.ReadDeviceDescriptor();
        Console.WriteLine($"USB {identity.VendorId:X4}:{identity.ProductId:X4}  bcdUSB={identity.UsbVersionBcd:X4}  {device.GetConnectionSpeed()}");
        foreach (var path in info.ReadLocationPaths()) Console.WriteLine($"位置 {path}");
        if (identity.ManufacturerIndex != 0 || identity.ProductIndex != 0 || identity.SerialNumberIndex != 0)
        {
            var languages = device.ReadSupportedLanguageIds();
            foreach (var (label, index) in new[] { ("厂商", identity.ManufacturerIndex), ("产品", identity.ProductIndex), ("序列号", identity.SerialNumberIndex) })
                if (index != 0) Console.WriteLine($"{label} {device.ReadStringDescriptor(index, languages[0])}");
        }
        var active = device.ReadActiveConfiguration();
        Console.WriteLine($"配置 {active?.ConfigurationValue}，接口组 {active?.Interfaces.Count}");
        var status = new byte[2];
        int count = await device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 0, 0, 0, status);
        if (count != 2) throw new InvalidDataException("GET_STATUS 未返回两个字节。");
        Console.WriteLine($"EP0 GET_STATUS {Convert.ToHexString(status)}");
    }
}
