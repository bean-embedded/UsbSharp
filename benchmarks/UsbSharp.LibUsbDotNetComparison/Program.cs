using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
using System.Runtime.InteropServices;
using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using UsbSharp.Benchmarks;

// 只在宿主策略实验中读取 .NET 11 实际使用的工作线程信号量。
if (args is ["--spin-identity", ..])
{
    var worker = typeof(ThreadPool).Assembly.GetType("System.Threading.PortableThreadPool+WorkerThread", throwOnError: true)!;
    var semaphore = worker.GetField("s_semaphore", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null)
        ?? throw new NotSupportedException("无法验证当前运行时的线程池信号量。");
    var spin = semaphore.GetType().GetField("_maxSpinCount", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(semaphore);
    using var file = File.OpenRead(typeof(UsbSharp.UsbDevice).Assembly.Location);
    Console.WriteLine($"SpinIdentity={spin} Pid={Environment.ProcessId} UsbSharp={Convert.ToHexString(SHA256.HashData(file))} Runtime={Environment.Version}");
    args = args[1..];
}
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

// CPU 差分的两个进程使用相同程序集，记录实际加载的库和窗口提供程序。
bool cpuDiff = args is ["--cpu-diff", "pool" or "session"];
bool multiEndpoint = cpuDiff && args[1] == "session";
if (cpuDiff)
{
    using var library = File.OpenRead(typeof(UsbSharp.UsbDevice).Assembly.Location);
    Console.WriteLine($"CpuDiff={args[1]} Pid={Environment.ProcessId} UsbSharp={Convert.ToHexString(SHA256.HashData(library))} Provider={BenchmarkEvents.Log.Guid}");
    args = ["usbsharp", "8", "--read-depth", "4"];
}
bool waitExperiment = args is [.., "--caller-wait", _];
bool notifyOnce = waitExperiment && args[^1] == "notify";
if (waitExperiment)
{
    if (args is not ["usbsharp", _, "--read-depth", "4", "--caller-wait", "when-any" or "notify" or "owner-scan" or "slot-receipt" or "scan-cancel-once" or "fixed-consumer" or "reuse-wait-hit" or "indexed-wait-hit"] &&
        args is not ["libusbdotnet", _, _, "--read-depth", "4", "--caller-wait", "when-any" or "notify"]) return 2;
    if (args[^1] == "owner-scan") Environment.SetEnvironmentVariable("USBSHARP_SESSION_TASKS", "owner-notify");
    if (args[^1] is "slot-receipt" or "scan-cancel-once" or "fixed-consumer" or "reuse-wait-hit" or "indexed-wait-hit") Environment.SetEnvironmentVariable("USBSHARP_SESSION_TASKS", args[^1]);
    Console.WriteLine($"CallerWait={args[^1]}");
    args = args[..^2];
}
int readDepth = 1;
// 深度对照为每个数据 IN 槽投递独立请求，默认命令保持原来的空闲超时策略。
bool depthComparison = args is [.., "--read-depth", _];
if (depthComparison)
{
    if (!int.TryParse(args[^1], out readDepth) || readDepth is not (1 or 4) || args[0] is not ("usbsharp" or "libusbdotnet"))
    {
        Console.Error.WriteLine("--read-depth 支持 usbsharp 或 libusbdotnet 的深度 1、4。");
        return 2;
    }
    args = args[..^2];
}

bool managed = args.Length > 0 && args[0] is "usbsharp" or "usbsharp-workers";
int rounds = 1;
if (args.Length is < 2 or > 3 || !int.TryParse(args[1], out int seconds) || seconds is < 1 or > 300 ||
    (managed ? args.Length == 3 && (!int.TryParse(args[2], out rounds) || rounds is < 1 or > 30)
             : args is not ["libusbdotnet", _, _]))
{
    Console.Error.WriteLine("用法：usbsharp|usbsharp-workers <秒数> [同进程轮数 1～30] | libusbdotnet <秒数> <libusb-1.0.dll 路径>（异步对照可追加 --read-depth 1|4）");
    return 2;
}

using var stop = new CancellationTokenSource();
ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
Console.CancelKeyPress += cancel;
try
{
    if (managed)
    {
        foreach (int duration in waitExperiment || cpuDiff ? new[] { 2, seconds } : Enumerable.Repeat(seconds, rounds))
        {
            stop.Token.ThrowIfCancellationRequested();
            await CanLoopback.RunAsync(duration, 14, false, null, stop.Token, useWorkers: args[0] == "usbsharp-workers", readDepth: readDepth, notifyOnce: notifyOnce, multiEndpoint: multiEndpoint);
        }
    }
    else
    {
        foreach (int duration in waitExperiment ? new[] { 2, seconds } : new[] { seconds })
            await RunLibUsbDotNetAsync(Path.GetFullPath(args[2]), duration, stop.Token, readDepth, depthComparison, notifyOnce);
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception error) { Console.Error.WriteLine(error); return 1; }
finally { Console.CancelKeyPress -= cancel; }

static async Task RunLibUsbDotNetAsync(string libraryPath, int seconds, CancellationToken token, int readDepth, bool depthComparison, bool notifyOnce)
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
        await benchmark.RunBoardAsync(seconds, 14, token, readDepth: readDepth, notifyOnce: notifyOnce);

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
            // 多槽的单笔空读若自行重投，会改变同一端点上的原生提交顺序。
            // 对照模式为数据请求留出初始/最终统计的等待时间，超时后交给调用方收尾。
            bool orderedData = depthComparison && address == 0x81;
            int timeout = orderedData ? 5000 : 250;
            while (true)
            {
                var (error, count) = await reader.ReadAsync(buffer, timeout).ConfigureAwait(false);
                if (error == Error.Success || (error == Error.Timeout && count > 0)) return count;
                if (error != Error.Timeout) throw new IOException($"IN 0x{address:X2}：{error}。");
                // 无数据超时后检查停止请求，原始 ReadAsync 已完成，才允许复用缓冲区。
                cancellation.ThrowIfCancellationRequested();
                if (orderedData) throw new TimeoutException("数据 IN 在 5 秒内没有返回，已停止本轮对照。");
            }
        }
    }
    finally { NativeLibrary.Free(library); }
}

[UnmanagedFunctionPointer(CallingConvention.Winapi)]
internal delegate int SetRawIo(DeviceHandle device, byte endpoint, int enable);
