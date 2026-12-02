using System.Buffers.Binary;
using System.Diagnostics;
using UsbSharp;
using UsbSharp.Discovery;

internal static class Usb2CanFdBulkSample
{
    // 单路 App 在 Windows 上注册的 Vendor 设备接口类，可用 enumerate 列出实例。
    internal static readonly Guid InterfaceClass = new("1d4b2365-4749-48ea-b38a-7c6fdddd7e26");
    private const int TimeoutMs = 3000;

    internal static async Task RunAsync(string? path)
    {
        await using var device = UsbDevice.Open(path ?? FindSinglePath());
        await VerifyAsync(device);
    }

    internal static string FindSinglePath()
    {
        var devices = UsbDeviceEnumerator.Enumerate(InterfaceClass);
        if (devices.Count == 0)
            throw new IOException("未找到 USB2CANFD-S 的 WinUSB 接口。可在监听命令中指定已知设备路径等候接入。");
        if (devices.Count > 1)
            throw new IOException($"发现多个候选接口。请用 enumerate {InterfaceClass} 列出路径，再指定一台设备。");
        return devices[0].DevicePath;
    }

    internal static async Task<UsbEndpoint> VerifyAsync(UsbDevice device)
    {
        byte[] descriptor = new byte[18]; // USB_DEVICE_DESCRIPTOR 的 VID、PID 分别位于偏移 8、10。
        if (device.ReadDescriptor(1, 0, 0, descriptor) != descriptor.Length || descriptor[0] != 18 || descriptor[1] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(8)) != 0x34B7 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(10)) != 0x6877)
            throw new InvalidDataException("指定路径不是 VID=34B7、PID=6877 的 USB2CANFD-S。");

        // 本型号接口 0 是初始接口，关联索引 0 对应接口 1。发包前核实描述符和端点角色。
        var control = device.GetAssociatedInterface(0);
        if (control.InterfaceNumber != 1)
            throw new InvalidDataException($"预期接口 1，实际为 {control.InterfaceNumber}。");
        var endpoints = control.QueryEndpoints();
        UsbEndpoint FindBulk(byte address) => endpoints.FirstOrDefault(endpoint =>
            endpoint.AlternateSetting == 0 && endpoint.TransferType == UsbTransferType.Bulk && endpoint.PipeId == address)
            ?? throw new InvalidDataException($"接口 1 的 alt 0 缺少 Bulk 端点 0x{address:X2}。");
        var output = FindBulk(0x02);
        var input = FindBulk(0x82);
        Console.WriteLine($"接口 1 alt 0 | Bulk OUT 0x02 MPS={output.MaximumPacketSize} | Bulk IN 0x82 MPS={input.MaximumPacketSize}");

        // 一个 OUT 对应一个 IN。只有前一条应答完整且业务载荷有效才继续。
        byte[] reply = new byte[Usb2CanFdProtocol.MaxReplySize];
        byte version = Usb2CanFdProtocol.GetVersion;
        byte[] request = Usb2CanFdProtocol.BuildQuery(version);
        var timer = Stopwatch.StartNew();
        device.SetPipeTimeoutMilliseconds(output, TimeoutMs);
        CheckWrite(device.Write(output, request), request.Length);
        int count;
        do
        {
            // 整包的后续 ZLP 有可能使读返回零。多次读共用同一笔事务的剩余时间。
            long remaining = TimeoutMs - timer.ElapsedMilliseconds;
            if (remaining <= 0)
                throw new TimeoutException("GET_VERSION 等待应答超时。");
            device.SetPipeTimeoutMilliseconds(input, (uint)remaining);
            count = device.Read(input, reply);
        } while (count == 0);
        string versionText = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(version, reply.AsSpan(0, count)));
        Console.WriteLine($"PASS GET_VERSION（同步） OUT={request.Length} B IN={count} B | {versionText}");

        byte info = Usb2CanFdProtocol.GetModuleInfo;
        request = Usb2CanFdProtocol.BuildQuery(info);
        device.SetPipeTimeoutMilliseconds(input, TimeoutMs);
        using var deadline = new CancellationTokenSource(TimeoutMs);
        try
        {
            CheckWrite(await device.WriteAsync(output, request, deadline.Token), request.Length);
            do
            {
                deadline.Token.ThrowIfCancellationRequested();
                count = await device.ReadAsync(input, reply, deadline.Token);
            } while (count == 0);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("GET_MODULE_INFO 收发超时。");
        }
        string infoText = Usb2CanFdProtocol.DescribeModule(Usb2CanFdProtocol.ParseReply(info, reply.AsSpan(0, count)));
        Console.WriteLine($"PASS GET_MODULE_INFO（异步） OUT={request.Length} B IN={count} B | {infoText}");
        return input;
    }

    private static void CheckWrite(int count, int expected)
    {
        if (count != expected)
            throw new IOException($"Bulk OUT 短写，预期 {expected} B，实际 {count} B。");
    }
}
