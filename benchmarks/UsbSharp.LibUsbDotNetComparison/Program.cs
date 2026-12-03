using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using UsbSharp.Benchmarks;

if (args is ["--identity"])
{
    var library = typeof(UsbSharp.UsbDevice).Assembly;
    using var file = File.OpenRead(library.Location);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        UsbSharpVersion = library.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        UsbSharpSha256 = Convert.ToHexString(SHA256.HashData(file)),
        Framework = RuntimeInformation.FrameworkDescription,
        Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
        BenchmarkVersion = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    }));
    return 0;
}

bool managed = args.Length > 0 && args[0] is "usbsharp" or "usbsharp-workers";
int rounds = 1;
if (args.Length is < 2 or > 3 || !int.TryParse(args[1], out int seconds) || seconds is < 1 or > 300 ||
    (managed ? args.Length == 3 && (!int.TryParse(args[2], out rounds) || rounds is < 1 or > 30)
             : args is not ["libusbdotnet", _, _]))
{
    Console.Error.WriteLine("用法：usbsharp|usbsharp-workers <秒数> [同进程轮数 1～30] | libusbdotnet <秒数> <libusb-1.0.dll 路径>");
    return 2;
}

using var stop = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.CancelKeyPress += cancel;
try
{
    if (managed)
    {
        for (int round = 1; round <= rounds; round++)
        {
            stop.Token.ThrowIfCancellationRequested();
            await CanLoopback.RunAsync(seconds, 14, false, null, stop.Token, useWorkers: args[0] == "usbsharp-workers");
        }
    }
    else
        await RunLibUsbDotNetAsync(Path.GetFullPath(args[2]), seconds, stop.Token);
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }
finally { Console.CancelKeyPress -= cancel; }

static async Task RunLibUsbDotNetAsync(string libraryPath, int seconds, CancellationToken token)
{
    _ = Usb2CanFdBoard.FindSingle();
    // 两边使用同一 WinUSB 设备。预载指定 libusb，并确认封装实际装入的模块。
    nint library = NativeLibrary.Load(libraryPath);
    try
    {
        using var context = new UsbContext();
        using var process = Process.GetCurrentProcess();
        var module = process.Modules.Cast<ProcessModule>().Single(m =>
            string.Equals(m.ModuleName, "libusb-1.0.dll", StringComparison.OrdinalIgnoreCase));
        if (!StringComparer.OrdinalIgnoreCase.Equals(module.FileName, libraryPath))
            throw new InvalidOperationException($"LibUsbDotNet 加载了其他 DLL：{module.FileName}");
        using var devices = context.List();
        var matches = devices.Where(d => d.VendorId == 0x34b7 && d.ProductId == 0x6877).ToArray();
        if (matches.Length != 1) throw new IOException($"需要恰好一台 USB2CANFD-S，libusb 找到 {matches.Length} 台。");
        var board = matches[0];
        board.Open();
        for (int i = 0; i < 3; i++)
            if (!board.ClaimInterface(i)) throw new IOException($"无法声明接口 {i}。");
        // 该封装未公开 RAW_IO 设置。仅配置阶段用原生入口关闭此策略。
        var setRaw = Marshal.GetDelegateForFunctionPointer<SetRawIo>(NativeLibrary.GetExport(library, "libusb_endpoint_set_raw_io"));
        int status = setRaw(board.DeviceHandle, 0x81, 0);
        if (status < 0) throw new IOException($"无法关闭 RAW_IO，libusb={status}。");
        var readers = new Dictionary<byte, UsbEndpointReader>();
        var writers = new Dictionary<byte, UsbEndpointWriter>();
        foreach (byte address in new byte[] { 0x81, 0x82, 0x83 })
            readers.Add(address, board.OpenEndpointReader((ReadEndpointID)address));
        foreach (byte address in new byte[] { 0x01, 0x02 })
            writers.Add(address, board.OpenEndpointWriter((WriteEndpointID)address));

        var benchmark = new CanLoopback(Transfer, $"LibUsbDotNet 3.0.224 / libusb {NativeLibraryVersion.Version}", false);
        await benchmark.RunBoardAsync(seconds, 14, token);

        async Task<int> Transfer(byte address, Memory<byte> buffer, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            if (writers.TryGetValue(address, out var writer))
            {
                var (error, count) = await writer.WriteAsync(buffer, 3000).ConfigureAwait(false);
                if (error != Error.Success) throw new IOException($"OUT 0x{address:X2}：{error}，已传 {count} B。");
                return count;
            }
            var reader = readers[address];
            while (true)
            {
                var (error, count) = await reader.ReadAsync(buffer, 250).ConfigureAwait(false);
                if (error == Error.Success || (error == Error.Timeout && count > 0)) return count;
                if (error != Error.Timeout) throw new IOException($"IN 0x{address:X2}：{error}。");
                // 无数据超时后检查停止请求，原始 ReadAsync 已完成，才允许复用缓冲区。
                cancellation.ThrowIfCancellationRequested();
            }
        }
    }
    finally { NativeLibrary.Free(library); }
}

[UnmanagedFunctionPointer(CallingConvention.Winapi)]
internal delegate int SetRawIo(DeviceHandle device, byte endpoint, int enable);
