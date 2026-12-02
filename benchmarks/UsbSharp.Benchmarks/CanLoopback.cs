using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using UsbSharp.Discovery;

namespace UsbSharp.Benchmarks;

internal sealed class CanLoopback
{
    private readonly UsbDevice _device;
    private readonly UsbEndpoint _command, _reply, _status, _tx, _rx;
    private CanLoopback(UsbDevice device)
    {
        _device = device;
        byte[] descriptor = new byte[18];
        if (device.ReadDescriptor(1, 0, 0, descriptor) != 18 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(8)) != 0x34B7 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(10)) != 0x6877)
            throw new InvalidDataException("设备描述符与 USB2CANFD-S 不符。");
        var control = device.GetAssociatedInterface(0).QueryEndpoints();
        var data = device.GetAssociatedInterface(1).QueryEndpoints();
        _command = Pipe(control, 1, 0x02); _reply = Pipe(control, 1, 0x82);
        _tx = Pipe(data, 2, 0x01); _rx = Pipe(data, 2, 0x81);
        _status = Pipe(device.QueryEndpoints(), 0, 0x83);
    }

    private static UsbEndpoint Pipe(IReadOnlyList<UsbEndpoint> endpoints, int number, byte address) =>
        endpoints.Single(e => e.InterfaceNumber == number && e.AlternateSetting == 0 && e.PipeId == address && e.TransferType == UsbTransferType.Bulk);

    internal static async Task RunAsync(int seconds, int window, CancellationToken token)
    {
        var devices = UsbDeviceEnumerator.Enumerate(new Guid("1d4b2365-4749-48ea-b38a-7c6fdddd7e26"));
        if (devices.Count != 1) throw new IOException($"需要一台 USB2CANFD-S，当前找到 {devices.Count} 台。");
        await using var device = UsbDevice.Open(devices[0].DevicePath);
        await new CanLoopback(device).RunBoardAsync(seconds, window, token);
    }

    private async Task<byte[]> Command(byte cmd, byte[] payload, int expected = -1)
    {
        byte[] request = Usb2CanFdProtocol.BuildRequest(cmd, payload), reply = new byte[512];
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            if (await _device.WriteAsync(_command, request, limit.Token) != request.Length) throw new IOException($"命令 {cmd} 短写。");
            int count;
            do { count = await _device.ReadAsync(_reply, reply, limit.Token); } while (count == 0);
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
                int n = await _device.ReadAsync(_status, buffer, limit.Token);
                if (n > 0) credit.Accept(buffer.AsSpan(0, n));
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("0x83 未返回 CAN0 状态快照。"); }
        return credit.Enabled.Value;
    }

    private async Task RunBoardAsync(int seconds, int window, CancellationToken token)
    {
        Console.WriteLine(Usb2CanFdProtocol.DescribeVersion(await Command(6, [])));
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
        try
        {
            if (watchdog[0] != 0) await Command(23, new byte[5], 0);
            bool enabled = await ReadEnabled(token);
            Console.WriteLine($"CAN0 原配置={Convert.ToHexString(original)}，enabled={enabled}，watchdog={watchdog[0]}，测试数据段={clock / 16} bit/s。");
            token.ThrowIfCancellationRequested();
            try
            {
                await Enable(false);
                await Configure(loop);
                var credit = await Sync();
                await Enable(true);
                await CanLoopbackStream.MeasureAsync(_device, _tx, _rx, _status, credit, seconds, window, token);
            }
            finally
            {
                try
                {
                    await Enable(false);
                    try { await WaitIdle(); }
                    catch (TimeoutException) { await Command(15, [0], 0); }
                }
                finally
                {
                    await Configure(original);
                    await Enable(enabled);
                }
                Console.WriteLine($"CAN0 原位定时及模式已读回，使能状态已恢复为 {enabled}。");
            }
        }
        finally { if (watchdog[0] != 0) await Command(23, watchdog, 0); }
    }
}
