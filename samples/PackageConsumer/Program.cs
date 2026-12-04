using UsbSharp;
using UsbSharp.Discovery;

if (args.Length is < 1 or > 2 || !Guid.TryParse(args[0], out var interfaceClass) ||
    (args.Length == 2 && args[1] != "--inspect"))
{
    Console.Error.WriteLine("用法：PackageConsumer <设备接口类 GUID> [--inspect]");
    return 2;
}

var devices = UsbDeviceEnumerator.Enumerate(interfaceClass);
Console.WriteLine($"{interfaceClass:D} 匹配 {devices.Count} 个设备接口。");
foreach (UsbDeviceInfo info in devices)
    Console.WriteLine(info.DevicePath);

if (args.Length == 2)
{
    if (devices.Count != 1)
    {
        Console.Error.WriteLine("--inspect 需要恰好一个匹配的设备接口。");
        return 1;
    }

    await using var device = devices[0].Open();
    await DeviceInspection.InspectAsync(devices[0], device);
    foreach (var endpoint in device.QueryEndpoints())
        Console.WriteLine($"0x{endpoint.PipeId:X2} {endpoint.TransferType} 包长 {endpoint.MaximumPacketSize}");
}
return 0;
