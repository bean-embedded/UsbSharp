using UsbSharp;
using UsbSharp.Discovery;

internal static class Usb2CanFdWatchSample
{
    internal static async Task RunAsync(string? path, CancellationToken stop)
    {
        if (path is null)
        {
            await WatchTargetAsync(Usb2CanFdBoard.FindSingle(), stop);
            return;
        }

        // 指定的路径可能尚未接入。按两版接口类监听，只有路径匹配时才打开设备。
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var current = WatchTargetAsync(new UsbDeviceInfo(path, Usb2CanFdBoard.CurrentClass), listening.Token);
        var legacy = WatchTargetAsync(new UsbDeviceInfo(path, Usb2CanFdBoard.LegacyClass), listening.Token);
        await Task.WhenAny(current, legacy);
        await listening.CancelAsync();
        await Task.WhenAll(current, legacy);
    }

    private static async Task WatchTargetAsync(UsbDeviceInfo target, CancellationToken stop)
    {
        var connection = new UsbDeviceConnection(target);
        Task waiting = Task.CompletedTask;
        long readGeneration = 0;
        try
        {
            await foreach (var change in UsbDeviceWatcher.WatchAsync(target.InterfaceClassGuid, stop))
            {
                if (!StringComparer.OrdinalIgnoreCase.Equals(change.Device.DevicePath, target.DevicePath)) continue;
                Console.WriteLine($"{change.Kind} #{change.Generation}");
                if (change.Kind is UsbDeviceChangeKind.Removed or UsbDeviceChangeKind.Invalidated)
                {
                    try { await connection.ApplyAsync(change); }
                    catch (UsbException error) when (IsDisconnectError(error))
                    {
                        // DisposeAsync 在排空并释放句柄后报告取消时的驱动错误。
                        Console.Error.WriteLine($"关闭连接 #{change.Generation} 时驱动报告：{error.Message}");
                    }
                    if (change.Generation >= readGeneration)
                    {
                        await waiting;
                        waiting = Task.CompletedTask;
                    }
                    continue;
                }

                try
                {
                    var device = await connection.ApplyAsync(change);
                    if (device is null) continue;
                    // 若直接收到更高编号的到达，ApplyAsync 也已排空上一代。
                    await waiting;
                    var input = await Usb2CanFdBulkSample.VerifyAsync(device);
                    // 两条应答已收齐。没有下一条命令时，0x82 上的读取通常会一直挂起。
                    device.SetPipeTimeoutMilliseconds(input, 0);
                    readGeneration = change.Generation;
                    var read = device.ReadAsync(input, new byte[Usb2CanFdProtocol.MaxReplySize]);
                    if (!read.IsCompleted) Console.WriteLine($"连接 #{readGeneration} 的 0x82 读取已挂起。");
                    waiting = ObserveReadAsync(read, readGeneration, Console.Out, Console.Error);
                }
                catch (UsbException error) when (IsDisconnectError(error))
                {
                    // 枚举到路径和打开/查询之间板卡可能已经拔出，继续等待其通知。
                    Console.WriteLine($"连接 #{change.Generation} 本次操作失败，继续监听。{error.Message}");
                }
            }
        }
        finally
        {
            try { await connection.DisposeAsync(); }
            finally { await waiting; }
        }
    }

    // 路径消失、设备故障/断连或请求被中止都可能先于 PnP 移除通知到达。
    private static bool IsDisconnectError(UsbException error) => error.NativeErrorCode is 2 or 31 or 433 or 995 or 1167;

    // 读取完成即报告。设备通知仍由原来的 await foreach 顺序消费。
    internal static async Task ObserveReadAsync(Task<int> read, long generation, TextWriter output, TextWriter errors)
    {
        int count;
        try { count = await read.ConfigureAwait(false); }
        catch (Exception error)
        {
            errors.WriteLine($"连接 #{generation} 的 0x82 读取结束，{error.Message}");
            return;
        }
        output.WriteLine($"连接 #{generation} 的 0x82 读取结束，返回 {count} B。");
    }
}
