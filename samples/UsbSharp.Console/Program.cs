using UsbSharp;
using UsbSharp.Discovery;

if (args.Length != 2 || (args[0] != "enumerate" && args[0] != "open" && args[0] != "pipes"))
{
    Console.Error.WriteLine("用法：enumerate <设备接口类 GUID> | open <设备接口路径> | pipes <设备接口路径>");
    return 2;
}

try
{
    if (args[0] == "enumerate")
    {
        if (!Guid.TryParse(args[1], out Guid interfaceClassGuid))
        {
            Console.Error.WriteLine("设备接口类 GUID 格式无效。");
            return 2;
        }

        var devices = UsbDeviceEnumerator.Enumerate(interfaceClassGuid);
        foreach (var device in devices)
            Console.WriteLine(device.DevicePath);
        Console.WriteLine($"共 {devices.Count} 个设备接口。");
    }
    else
    {
        using var device = UsbDevice.Open(args[1]);
        Console.WriteLine($"已打开 WinUSB 接口：{device.DevicePath}");
        if (args[0] == "pipes")
        {
            foreach (UsbEndpoint endpoint in device.QueryEndpoints())
                Console.WriteLine($"0x{endpoint.PipeId:X2} {(endpoint.IsIn ? "IN" : "OUT")} " +
                    $"{endpoint.TransferType} MPS={endpoint.MaximumPacketSize} Interval={endpoint.Interval}");
        }
    }

    return 0;
}
catch (Exception error) when (error is UsbException or ArgumentException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
