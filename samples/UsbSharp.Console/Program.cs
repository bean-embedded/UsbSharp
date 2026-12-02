using UsbSharp;
using UsbSharp.Discovery;

try
{
    if (args is ["usb2canfd-bulk"] or ["usb2canfd-bulk", _])
    {
        await Usb2CanFdBulkSample.RunAsync(args.Length == 2 ? args[1] : null);
        return 0;
    }
    bool watchBoard = args is ["usb2canfd-watch"] or ["usb2canfd-watch", _] or ["usb2canfd-watch", _, _];
    if (watchBoard || args is ["watch", _] or ["watch", _, _])
    {
        Guid guid = default;
        if (!watchBoard && !Guid.TryParse(args[1], out guid))
        {
            Console.Error.WriteLine("设备接口类 GUID 格式无效。");
            return 2;
        }
        using var stop = new CancellationTokenSource();
        int secondsIndex = watchBoard ? 1 : 2;
        if (args.Length > secondsIndex)
        {
            if (!int.TryParse(args[secondsIndex], out int seconds) || seconds <= 0 || seconds > int.MaxValue / 1000)
            {
                Console.Error.WriteLine("监听时长应为正整数秒且不超过 2147483 秒。");
                return 2;
            }
            stop.CancelAfter(TimeSpan.FromSeconds(seconds));
        }
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            if (watchBoard)
                await Usb2CanFdWatchSample.RunAsync(args.Length == 3 ? args[2] : null, stop.Token);
            else
                await foreach (var change in UsbDeviceWatcher.WatchAsync(guid, stop.Token))
                    Console.WriteLine($"{change.Kind} #{change.Generation} {change.Device.DevicePath}");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Console.CancelKeyPress -= cancel; }
        return 0;
    }
    if (args.Length != 2 || args[0] is not ("enumerate" or "open" or "pipes"))
    {
        Console.Error.WriteLine("用法：enumerate <设备接口类 GUID> | open <设备接口路径> | pipes <设备接口路径> | usb2canfd-bulk [设备接口路径] | watch <设备接口类 GUID> [秒] | usb2canfd-watch [秒 [设备接口路径]]");
        return 2;
    }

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
catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or TimeoutException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
