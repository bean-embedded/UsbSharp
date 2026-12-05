using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

internal sealed record CanWorkload(string Firmware, uint CanClockHz, string ChannelTiming);

internal sealed class CanLoopback
{
    internal delegate Task<int> BulkTransfer(byte endpoint, Memory<byte> buffer, CancellationToken token);
    private readonly BulkTransfer _bulk;
    private readonly string _backend;
    private readonly bool _rawIo;
    private bool _wakeScanOnCancellation;
    private Func<TaskSessionAdapter>? _openTaskSession;
    private ReusableReadSession? _readSession;
    private Func<long>? _readAlternateQueries;
    private readonly Func<CanPipeWorkers>? _createWorkers;

    internal CanLoopback(BulkTransfer bulk, string backend, bool rawIo, Func<CanPipeWorkers>? createWorkers = null)
    {
        _bulk = bulk;
        _backend = backend;
        _rawIo = rawIo;
        _createWorkers = createWorkers;
    }

    private static UsbEndpoint Pipe(IReadOnlyList<UsbEndpoint> endpoints, int number, byte address) =>
        endpoints.FirstOrDefault(e => e.InterfaceNumber == number && e.AlternateSetting == 0 &&
            e.PipeId == address && e.TransferType == UsbTransferType.Bulk)
        ?? throw new IOException($"接口 {number} 的 Bulk 端点 0x{address:X2} 未找到。");

    internal static async Task<CanRun> RunAsync(int seconds, int window, bool? rawIoOverride, string? nativeDll, CancellationToken token, bool useWorkers = false, int readDepth = 1, bool notifyOnce = false, bool multiEndpoint = false)
    {
        if (readDepth is not (1 or 4) || (readDepth != 1 && (useWorkers || nativeDll is not null)))
            throw new ArgumentOutOfRangeException(nameof(readDepth));
        var deviceInfo = Usb2CanFdBoard.FindSingle();
        if (nativeDll is not null)
        {
            bool nativeRawIo = rawIoOverride ?? false;
            var native = new NativeLibUsb(nativeDll, nativeRawIo);
            return await CanCleanup.RunAsync(() => new CanLoopback(native.BulkAsync, $"libusb {native.Version}", nativeRawIo)
                .RunBoardAsync(seconds, window, token), errors => errors.TryAsync("关闭 libusb", () =>
                { native.Dispose(); return Task.CompletedTask; }));
        }

        var timeline = new StopTimeline();
        var device = UsbDevice.Open(deviceInfo.DevicePath);
        var run = await CanCleanup.RunAsync(() => RunUsbSharpAsync(device, seconds, window, rawIoOverride, token, useWorkers, timeline, readDepth, notifyOnce, multiEndpoint),
            errors => errors.TryAsync("关闭 WinUSB", async () =>
            {
                timeline.CloseStarted = Stopwatch.GetTimestamp();
                await device.DisposeAsync();
                timeline.Closed = Stopwatch.GetTimestamp();
            }));
        run = run with { StopTimingMilliseconds = timeline.GetTiming(useWorkers) };
        Console.WriteLine(JsonSerializer.Serialize(run));
        return run;
    }

    private static async Task<CanRun> RunUsbSharpAsync(UsbDevice device, int seconds, int window, bool? rawIoOverride,
        CancellationToken token, bool useWorkers, StopTimeline timeline, int readDepth, bool notifyOnce, bool multiEndpoint)
    {
        if (Environment.GetEnvironmentVariable("USBSHARP_NATIVE_COMPLETION") == "device-thread")
        {
            device.EnableDeviceCompletionWaitExperiment();
            Console.WriteLine("NativeCompletion=device-thread");
        }
        string? portMode = Environment.GetEnvironmentVariable("USBSHARP_NATIVE_COMPLETION");
        if (portMode is "iocp" or "iocp-length" or "iocp-storage" or "iocp-workers")
        {
            device.EnablePipeCompletionPortExperiment(packetLengths: portMode != "iocp", reuseStorage: portMode == "iocp-storage",
                systemWorkers: portMode == "iocp-workers");
            Console.WriteLine($"NativeCompletion={portMode}");
        }
        byte[] descriptor = new byte[18];
        if (device.ReadDescriptor(1, 0, 0, descriptor) != 18 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(8)) != 0x34B7 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(10)) != 0x6877)
            throw new InvalidDataException("设备描述符与 USB2CANFD-S 不符。");
        var control = device.GetAssociatedInterface(0).QueryEndpoints();
        var data = device.GetAssociatedInterface(1).QueryEndpoints();
        var rx = Pipe(data, 2, 0x81);
        var pipes = new Dictionary<byte, UsbEndpoint>
        {
            [0x02] = Pipe(control, 1, 0x02), [0x82] = Pipe(control, 1, 0x82),
            [0x01] = Pipe(data, 2, 0x01), [0x81] = rx, [0x83] = Pipe(device.QueryEndpoints(), 0, 0x83)
        };
        bool previous = device.GetPipePolicy(rx, UsbBooleanPipePolicy.RawIo);
        bool rawIo = rawIoOverride ?? previous;
        if (previous != rawIo) device.SetPipePolicy(rx, UsbBooleanPipePolicy.RawIo, rawIo);
        string? deliveryMode = Environment.GetEnvironmentVariable("USBSHARP_SESSION_TASKS");
        bool indexedWait = deliveryMode == "indexed-wait-hit";
        bool reuseWaitHit = indexedWait || deliveryMode == "reuse-wait-hit";
        bool fixedConsumer = reuseWaitHit || deliveryMode == "fixed-consumer";
        bool wakeScanOnCancellation = fixedConsumer || deliveryMode == "scan-cancel-once";
        bool reuseResults = wakeScanOnCancellation || deliveryMode == "slot-receipt";
        bool ownerNotify = reuseResults || deliveryMode == "owner-notify";
        bool taskDelivery = ownerNotify || deliveryMode == "1";
        if (taskDelivery && (multiEndpoint || useWorkers || notifyOnce || readDepth != 4))
            throw new ArgumentException("会话交付实验需要深度 4 的异步收发循环。");
        var backend = deliveryMode switch
        {
            "indexed-wait-hit" => "UsbSharp session indexed wait hit",
            "reuse-wait-hit" => "UsbSharp session wait hit",
            "fixed-consumer" => "UsbSharp session fixed consumer",
            "scan-cancel-once" => "UsbSharp session scan cancel once",
            "slot-receipt" => "UsbSharp session slot receipt",
            "owner-notify" => "UsbSharp session owner notification",
            "1" => "UsbSharp session Task delivery",
            _ when multiEndpoint => "UsbSharp multi-endpoint session",
            _ when useWorkers => "UsbSharp synchronous workers",
            _ => "UsbSharp"
        };
        var loopback = new CanLoopback(Transfer, backend, rawIo,
            multiEndpoint ? () => CanPipeWorkers.OpenSession(device, pipes, readDepth) : useWorkers ? () => CanPipeWorkers.Open(device, pipes) : null);
        loopback._wakeScanOnCancellation = wakeScanOnCancellation;
        if (taskDelivery) loopback._openTaskSession = () => new TaskSessionAdapter(readDepth,
            wake => SessionAdapter.Open(device, pipes, wake, readDepth, indexedWait), ownerNotify, reuseResults, fixedConsumer, reuseWaitHit);
        if (Environment.GetEnvironmentVariable("USBSHARP_ALT_QUERY") is { } queryMode)
        {
            if (queryMode is not ("native" or "reuse")) throw new ArgumentException("未知的备用设置实验模式。");
            var active = device.ReadActiveConfiguration() ?? throw new IOException("设备没有活动配置。");
            bool counted = Environment.GetEnvironmentVariable("USBSHARP_COUNT_ALT_QUERY") == "1";
            device.ConfigureAlternateQueryExperiment(queryMode == "reuse" ? active : null, counted);
            if (counted) loopback._readAlternateQueries = device.ReadAlternateQueryCount;
            Console.WriteLine("AlternateStudy=" + JsonSerializer.Serialize(new { Mode = queryMode, Counted = counted,
                Configuration = active.ConfigurationValue, Descriptor = Convert.ToHexString(active.Raw.Span) }));
        }
        string? mode = Environment.GetEnvironmentVariable("USBSHARP_READ_SESSION");
        await using var session = mode switch
        {
            null or "" => null,
            "registered" or "batch" when !useWorkers => new ReusableReadSession(device, rx, readDepth, 4096, mode == "batch"),
            _ => throw new ArgumentException("读取会话实验支持 registered 或 batch 异步模式。")
        };
        loopback._readSession = session;
        return await CanCleanup.RunAsync(() => loopback.RunBoardAsync(seconds, window, token, timeline, readDepth, notifyOnce),
            errors => errors.TryAsync("恢复 RAW_IO", () =>
            {
                if (previous != rawIo) device.SetPipePolicy(rx, UsbBooleanPipePolicy.RawIo, previous);
                return Task.CompletedTask;
            }));

        Task<int> Transfer(byte address, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var endpoint = pipes[address];
            return endpoint.IsIn ? device.ReadAsync(endpoint, buffer, cancellationToken) :
                device.WriteAsync(endpoint, buffer, cancellationToken);
        }
    }

    private async Task<byte[]> Command(byte cmd, byte[] payload, int expected = -1)
    {
        byte[] request = Usb2CanFdProtocol.BuildRequest(cmd, payload), reply = new byte[512];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            if (await _bulk(0x02, request, limit.Token) != request.Length) throw new IOException($"命令 {cmd} 短写。");
            int count;
            do { count = await _bulk(0x82, reply, limit.Token); } while (count == 0);
            var body = Usb2CanFdProtocol.ParseReply(cmd, reply.AsSpan(0, count)).ToArray();
            if (expected >= 0 && body.Length != expected) throw new InvalidDataException($"命令 {cmd} 期望 {expected} B，实收 {body.Length} B。");
            return body;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { throw new TimeoutException($"命令 {cmd} 超时。"); }
    }

    private async Task Enable(bool enabled)
    {
        byte[] result = await Command(enabled ? (byte)0 : (byte)1, [0], 2);
        if (result[0] != 1 || result[1] != (enabled ? 1 : 0)) throw new IOException("通道使能状态与请求不符。");
    }

    private async Task Configure(byte[] baud)
    {
        await Command(5, [0, ..baud], 0);
        await Task.Delay(1300); // ACK 仅表示已接受；等待固件周期任务重载硬件。
        var readback = await Command(13, [0], 25);
        if (!readback.AsSpan(0, 22).SequenceEqual(baud)) throw new IOException("通道配置读回不一致。");
    }

    private async Task<CanCredits> Sync()
    {
        uint id = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        byte[] request = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(request, id);
        return CanCredits.FromReply(await Command(26, request, 18), id);
    }

    private async Task WaitIdle()
    {
        var timer = Stopwatch.StartNew();
        do
        {
            byte[] state = await Command(27, [0], 5);
            if (state[4] == 0) return;
            await Task.Delay(20);
        } while (timer.Elapsed < TimeSpan.FromSeconds(2));
        throw new TimeoutException("CAN0 仍有在途帧。");
    }

    private async Task<bool> ReadEnabled(CancellationToken token)
    {
        var credit = await Sync();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        byte[] buffer = new byte[512];
        try
        {
            while (credit.Enabled is null)
            {
                int n = await _bulk(0x83, buffer, limit.Token);
                if (n > 0) credit.Accept(buffer.AsSpan(0, n));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("0x83 未返回 CAN0 状态快照。"); }
        return credit.Enabled.Value;
    }

    internal async Task<CanRun> RunBoardAsync(int seconds, int window, CancellationToken token, StopTimeline? timeline = null, int readDepth = 1, bool notifyOnce = false)
    {
        string firmware = Usb2CanFdProtocol.DescribeVersion(await Command(6, []));
        Console.WriteLine(firmware);
        var module = await Command(22, [], 71);
        uint clock = BinaryPrimitives.ReadUInt32LittleEndian(module.AsSpan(3));
        byte[] original = (await Command(13, [0], 25))[..22];
        byte[] loop = (byte[])original.Clone();
        loop[0] = (byte)((loop[0] & 0x0f) | 0x21); // 外部回环并启用 FD，保留仲裁段位定时。
        // 数据段每位 16 个时钟。80 MHz 模块对应 5 Mbit/s。
        BinaryPrimitives.WriteUInt16LittleEndian(loop.AsSpan(9), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(loop.AsSpan(11), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(loop.AsSpan(13), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(loop.AsSpan(15), 3);
        byte[] watchdog = await Command(23, [], 5);
        token.ThrowIfCancellationRequested();
        await WaitIdle();
        bool? restoreEnabled = null;
        return await CanCleanup.RunAsync(async () =>
        {
            if (watchdog[0] != 0) await Command(23, new byte[5], 0);
            bool enabled = await ReadEnabled(token);
            Console.WriteLine($"CAN0 原配置={Convert.ToHexString(original)}，enabled={enabled}，watchdog={watchdog[0]}，测试数据段={clock / 16} bit/s。");
            token.ThrowIfCancellationRequested();
            restoreEnabled = enabled;
            await Enable(false);
            await Configure(loop);
            var credit = await Sync();
            await Enable(true);
            var workload = new CanWorkload(firmware, clock, Convert.ToHexString(loop));
            using var taskSession = _openTaskSession?.Invoke();
            if (taskSession?.FixedConsumer is { } consumer) return await consumer.Run(() => Measure(null));
            if (_createWorkers is null) return await Measure(null);
            var workers = _createWorkers();
            return await CanCleanup.RunAsync(() => Measure(workers), errors => errors.TryAsync("恢复管道超时", () =>
            {
                workers.Dispose();
                return Task.CompletedTask;
            }));

            Task<CanRun> Measure(CanPipeWorkers? mode) => CanLoopbackStream.MeasureAsync(
                _bulk, _backend, _rawIo, credit, seconds, window, workload, token, mode, timeline, readDepth, _readSession, notifyOnce, taskSession, _readAlternateQueries, _wakeScanOnCancellation);
        }, async errors =>
        {
            if (restoreEnabled is bool enabled)
            {
                await errors.TryAsync("停止 CAN0 并等待空闲", async () =>
                {
                    await Enable(false);
                    try { await WaitIdle(); }
                    catch (TimeoutException) { await Command(15, [0], 0); }
                });
                await errors.TryAsync("恢复 CAN0 位定时和使能状态", async () =>
                {
                    await Configure(original);
                    await Enable(enabled);
                    Console.WriteLine($"CAN0 原位定时及模式已读回，使能状态已恢复为 {enabled}。");
                });
            }
            if (watchdog[0] != 0) await errors.TryAsync("恢复看门狗", () => Command(23, watchdog, 0));
        });
    }
}
