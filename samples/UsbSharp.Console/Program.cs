using System.Globalization;
using UsbSharp;
using UsbSharp.Discovery;
using UsbSharp.Samples;

try
{
    if (args is ["usb2canfd-bulk"] or ["usb2canfd-bulk", _])
    {
        await Usb2CanFdBulkSample.RunAsync(args.Length == 2 ? args[1] : null);
        return 0;
    }
    if (args.Length > 0 && args[0] == "stream-in")
    {
        if (args.Length != 7 || (args[2] != "initial" && !byte.TryParse(args[2], out _)) ||
            !byte.TryParse(args[3], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte pipe) ||
            !int.TryParse(args[4], out int blockSize) || !int.TryParse(args[5], out int depth) ||
            !int.TryParse(args[6], out int seconds) || seconds is < 1 or > 86400)
        {
            Console.Error.WriteLine("用法：stream-in <设备接口路径> <initial 或关联接口索引> <IN 地址十六进制> <块字节数> <深度> <秒数 1～86400>");
            return 2;
        }

        await using var device = UsbDevice.Open(args[1]);
        var endpoints = args[2] == "initial" ? device.QueryEndpoints() : device.GetAssociatedInterface(byte.Parse(args[2])).QueryEndpoints();
        var input = endpoints.FirstOrDefault(e => e.PipeId == pipe && e.IsIn && e.TransferType == UsbTransferType.Bulk)
            ?? throw new ArgumentException($"所选接口没有地址为 0x{pipe:X2} 的 Bulk IN 端点。");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += cancel;
        long blocks = 0, bytes = 0;
        try
        {
            await PooledBulkReader.RunAsync(blockSize, depth,
                (buffer, token) => device.ReadAsync(input, buffer, token),
                (data, _) =>
                {
                    // 在此处理实际收到的切片。需要在回调结束后保存数据时，在这里复制。
                    blocks++;
                    bytes += data.Length;
                    return ValueTask.CompletedTask;
                }, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Console.CancelKeyPress -= cancel; }
        Console.WriteLine($"Bulk IN 0x{pipe:X2} 已排空。已处理 {blocks} 块、{bytes} B，读取深度 {depth}。");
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
    if (args.Length > 0 && args[0] == "enumerate")
    {
        IReadOnlyList<UsbDeviceInfo> devices;
        if (args.Length == 2 && Guid.TryParse(args[1], out var guid))
            devices = UsbDeviceEnumerator.Enumerate(guid);
        else if (args.Length == 3 && args[1].Length is >= 1 and <= 4 && args[2].Length is >= 1 and <= 4 &&
            ushort.TryParse(args[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var vid) &&
            ushort.TryParse(args[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var pid))
            devices = UsbDeviceEnumerator.Enumerate(vid, pid);
        else
        {
            Console.Error.WriteLine("用法：enumerate <设备接口类 GUID> 或 enumerate <VID> <PID>（1～4 位十六进制，如 34B7 6877）");
            return 2;
        }
        foreach (var device in devices)
            Console.WriteLine(device.DevicePath);
        Console.WriteLine($"共 {devices.Count} 个设备接口。");
        return 0;
    }
    if (args.Length != 2 || args[0] is not ("open" or "pipes"))
    {
        Console.Error.WriteLine("用法：enumerate <设备接口类 GUID> | enumerate <VID> <PID> | open <设备接口路径> | pipes <设备接口路径> | usb2canfd-bulk [设备接口路径] | stream-in <设备接口路径> <接口索引> <IN 地址> <块字节数> <深度> <秒数> | watch <设备接口类 GUID> [秒] | usb2canfd-watch [秒 [设备接口路径]]");
        return 2;
    }

    using var opened = UsbDevice.Open(args[1]);
    Console.WriteLine($"已打开 WinUSB 接口：{opened.DevicePath}");
    if (args[0] == "pipes")
    {
        foreach (UsbEndpoint endpoint in opened.QueryEndpoints())
            Console.WriteLine($"0x{endpoint.PipeId:X2} {(endpoint.IsIn ? "IN" : "OUT")} " +
                $"{endpoint.TransferType} MPS={endpoint.MaximumPacketSize} Interval={endpoint.Interval}");
    }

    return 0;
}
catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or TimeoutException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
