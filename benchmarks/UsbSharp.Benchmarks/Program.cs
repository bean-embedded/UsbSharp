using System.Reflection;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Benchmarks;

using var stop = new CancellationTokenSource();
ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.CancelKeyPress += onCancel;
try
{
    if (args.Length > 0 && args[0] == "usb2canfd-soak")
    {
        if (args.Length != 4 || !int.TryParse(args[1], out int cycles) || cycles is < 1 or > 1440 ||
            !int.TryParse(args[2], out int cycleSeconds) || cycleSeconds is < 1 or > 300)
        {
            Console.Error.WriteLine("用法：usb2canfd-soak <轮数 1～1440> <每轮发帧秒数 1～300> <新报告.jsonl>");
            return 2;
        }
        await CanSoak.RunAsync(args[3], cycles, cycleSeconds, stop.Token,
            token => CanLoopback.RunAsync(cycleSeconds, 14, false, null, token));
        return 0;
    }
    if (args is ["usb2canfd-compare", var oldPath, var newPath])
    {
        var baseline = CanSeries.Read(oldPath);
        var current = CanSeries.Read(newPath);
        var (change, warn) = CanSeries.Compare(baseline, current);
        Console.WriteLine($"有效帧/s 中位数 {baseline.Summary["FramesPerSecond"].Median:F1} → {current.Summary["FramesPerSecond"].Median:F1}，变化 {change:+0.00;-0.00;0.00}%。");
        if (warn) Console.Error.WriteLine($"警告：吞吐下降达到 {CanSeries.WarningPercent}%。");
        return 0;
    }
    if (args is ["usb2canfd-series", var duration, var frameWindow, var policy, var location, var power, var path])
    {
        if (!int.TryParse(duration, out int secondsPerRun) || secondsPerRun is < 1 or > 300 ||
            !int.TryParse(frameWindow, out int limit) || limit is < 1 or > 96 || policy is not ("raw-on" or "raw-off") ||
            string.IsNullOrWhiteSpace(location) || !Guid.TryParse(power, out var scheme) || scheme == Guid.Empty)
            throw new ArgumentException("用法：usb2canfd-series <秒数 1～300> <在途上限 1～96> <raw-off|raw-on> <USB 位置路径> <电源计划 GUID> <新报告路径>");
        if (File.Exists(path)) throw new IOException($"报告已存在：{path}");
        var host = CanHost.Current(location, scheme);
        var captured = DateTimeOffset.UtcNow;
        var version = typeof(UsbDevice).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        Console.WriteLine("预热");
        Task<CanRun> Run() => CanLoopback.RunAsync(secondsPerRun, limit, policy == "raw-on", null, stop.Token);
        var warmup = await Run();
        var runs = new CanRun[CanSeries.Measurements];
        for (int i = 0; i < runs.Length; i++)
        {
            stop.Token.ThrowIfCancellationRequested();
            Console.WriteLine($"测量 {i + 1}/{runs.Length}");
            runs[i] = await Run();
        }
        var report = new CanSeries(2, captured, version, host, warmup, runs);
        report.Save(path);
        Console.WriteLine($"已保存 {path}，有效帧/s 中位数 {report.Summary["FramesPerSecond"].Median:F1}。");
        return 0;
    }
    int window = 14;
    if (args.Length > 0 && args[0] == "usb2canfd-loopback")
    {
        if (args.Length is < 2 or > 5 || !int.TryParse(args[1], out int loopSeconds) || loopSeconds is < 1 or > 300 ||
            (args.Length >= 3 && (!int.TryParse(args[2], out window) || window is < 1 or > 96)) ||
            (args.Length >= 4 && args[3] is not ("raw-off" or "raw-on")))
        {
            Console.Error.WriteLine("用法：usb2canfd-loopback <秒数 1～300> [在途上限 1～96 [raw-off|raw-on [libusb DLL 路径]]]");
            return 2;
        }
        await CanLoopback.RunAsync(loopSeconds, window, args.Length >= 4 ? args[3] == "raw-on" : null,
            args.Length == 5 ? args[4] : null, stop.Token);
        return 0;
    }
    if (args.Length != 6 || !byte.TryParse(args[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out byte pipeId) ||
        !int.TryParse(args[3], out int blockSize) || !int.TryParse(args[4], out int depth) ||
        !int.TryParse(args[5], out int seconds) || seconds is < 1 or > 86400 ||
        (args[1] != "initial" && !byte.TryParse(args[1], out _)))
    {
        Console.Error.WriteLine("用法：<设备接口路径> <initial 或关联接口索引> <IN 地址十六进制，如 81> <块字节数> <深度> <秒数 1～86400>");
        return 2;
    }
    await using var device = UsbDevice.Open(args[0]);
    var endpoints = args[1] == "initial" ? device.QueryEndpoints() : device.GetAssociatedInterface(byte.Parse(args[1])).QueryEndpoints();
    var endpoint = endpoints.FirstOrDefault(e => e.PipeId == pipeId && e.IsIn && e.TransferType == UsbTransferType.Bulk)
        ?? throw new ArgumentException($"所选接口在设置索引 0 下没有地址为 0x{pipeId:X2} 的 Bulk IN 端点。");
    uint maxTransfer = device.GetMaximumTransferSizeBytes(endpoint);
    bool rawIo = device.GetPipePolicy(endpoint, UsbBooleanPipePolicy.RawIo);
    uint timeoutMs = device.GetPipeTimeoutMilliseconds(endpoint);
    if (rawIo && (blockSize > maxTransfer || endpoint.MaximumPacketSize == 0 || blockSize % endpoint.MaximumPacketSize != 0))
        throw new ArgumentException("当前已开启 RAW_IO，块大小须为包长的整数倍且在驱动单次传输上限内。");

    Task<int> Read(Memory<byte> buffer, CancellationToken token) => device.ReadAsync(endpoint, buffer, token);
    await BulkInBenchmark.MeasureAsync(blockSize, depth, TimeSpan.FromSeconds(1), Read, stop.Token);
    var result = await BulkInBenchmark.MeasureAsync(blockSize, depth, TimeSpan.FromSeconds(seconds), Read, stop.Token);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        Architecture = RuntimeInformation.ProcessArchitecture.ToString(), Framework = RuntimeInformation.FrameworkDescription,
        endpoint.InterfaceNumber, endpoint.AlternateSetting, Pipe = $"0x{pipeId:X2}", endpoint.MaximumPacketSize,
        MaxTransferBytes = maxTransfer, RawIo = rawIo, PipeTimeoutMs = timeoutMs, BlockBytes = blockSize, Depth = depth,
        WarmupSeconds = 1, Result = result
    }, new JsonSerializerOptions { WriteIndented = true }));
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception error) when (error is AggregateException or IOException or InvalidDataException or ArgumentException or TimeoutException or BadImageFormatException or DllNotFoundException or EntryPointNotFoundException or JsonException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally { Console.CancelKeyPress -= onCancel; }
