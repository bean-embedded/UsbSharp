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
catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or TimeoutException or BadImageFormatException or DllNotFoundException or EntryPointNotFoundException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
finally { Console.CancelKeyPress -= onCancel; }
