using System.Buffers.Binary;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Benchmarks;
using UsbSharp.Discovery;
using UsbSharp.Samples;

internal static class BulkInBenchmarkTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Benchmark: 分槽缓冲、短读、零字节与截止后完成", () => ActualCounts().GetAwaiter().GetResult()),
        ("Benchmark: 一槽失败后等待其他读取排空并保留错误", () => FailureDrain().GetAwaiter().GetResult())
    ];

    private static async Task ActualCounts()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var perBuffer = new Dictionary<byte[], int>();
        var result = await BulkInBenchmark.MeasureAsync(512, 3, TimeSpan.FromSeconds(1), Read, limit.Token);
        Check.Equal(3, perBuffer.Count);
        Check.True(perBuffer.Values.All(count => count == 3));
        Check.Equal(21L, result.Bytes);
        Check.Equal(9L, result.Submissions);
        Check.Equal(6L, result.Reads);
        Check.Equal(3L, result.EmptyReads);
        Check.Equal(6, result.LatencySamples);
        Check.True(result.P50Milliseconds <= result.P95Milliseconds && result.P95Milliseconds <= result.P99Milliseconds);

        async Task<int> Read(Memory<byte> memory, CancellationToken token)
        {
            Check.True(MemoryMarshal.TryGetArray<byte>(memory, out var segment));
            int n;
            lock (perBuffer) n = perBuffer[segment.Array!] = perBuffer.GetValueOrDefault(segment.Array!) + 1;
            if (n == 1) return 7;
            if (n == 2) return 0;
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            return 99; // 计时结束后读取才成功，不能计入稳定窗口。
        }
    }

    private static async Task FailureDrain()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var otherStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("模拟 IN 失败");
        int entered = 0;
        var run = BulkInBenchmark.MeasureAsync(64, 2, TimeSpan.FromSeconds(8), Read, limit.Token);
        try
        {
            await cancelObserved.Task.WaitAsync(limit.Token);
            Check.True(!run.IsCompleted);
        }
        finally { release.TrySetResult(); }
        try { await run; throw new InvalidOperationException("预期报告具体槽位的传输错误。"); }
        catch (IOException error) { Check.True(ReferenceEquals(failure, error)); }

        async Task<int> Read(Memory<byte> _, CancellationToken token)
        {
            if (Interlocked.Increment(ref entered) == 1)
            {
                await otherStarted.Task.WaitAsync(token);
                throw failure;
            }
            otherStarted.SetResult();
            using var notification = token.Register(() => cancelObserved.TrySetResult());
            await release.Task.WaitAsync(limit.Token);
            return 0;
        }
    }

    // 显式板卡用例，只发一次 GET_VERSION。在同一会话中给基准提供可以核对的真实短包。
    internal static async Task CheckBoardAsync(bool stream)
    {
        var paths = UsbDeviceEnumerator.Enumerate(new Guid("1d4b2365-4749-48ea-b38a-7c6fdddd7e26"));
        if (paths.Count != 1) throw new IOException("本用例需要一台 USB2CANFD-S。");
        await using var device = UsbDevice.Open(paths[0].DevicePath);
        byte[] descriptor = new byte[18];
        if (device.ReadDescriptor(1, 0, 0, descriptor) != 18 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(8)) != 0x34B7 ||
            BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(10)) != 0x6877)
            throw new InvalidDataException("USB2CANFD-S 设备描述符不匹配。");
        var control = device.GetAssociatedInterface(0);
        Check.Equal((byte)1, control.InterfaceNumber);
        var endpoints = control.QueryEndpoints();
        UsbEndpoint Bulk(byte pipe) => endpoints.Single(e => e.PipeId == pipe && e.TransferType == UsbTransferType.Bulk && e.AlternateSetting == 0);
        var input = Bulk(0x82);
        var output = Bulk(0x02);
        if (stream)
        {
            await CheckBoardStreamAsync(device, input, output);
            return;
        }
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int issued = 0, frameBytes = 0;
        string? version = null;
        var measure = BulkInBenchmark.MeasureAsync(512, 2, TimeSpan.FromSeconds(2), Read, limit.Token);
        try
        {
            await Task.WhenAny(ready.Task, measure).WaitAsync(limit.Token);
            if (!ready.Task.IsCompleted) { await measure; throw new IOException("未投递两笔读取。"); }
            byte[] request = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
            Check.Equal(request.Length, await device.WriteAsync(output, request, limit.Token));
        }
        catch
        {
            await limit.CancelAsync();
            try { await measure; } catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
            throw;
        }
        var result = await measure;
        Check.True(frameBytes > 0 && version is not null);
        Check.Equal((long)frameBytes, result.Bytes);
        Check.Equal(1L, result.Reads - result.EmptyReads);
        Console.WriteLine($"PASS USB2CANFD: {version}，有效应答 {frameBytes} B，基准计入 {result.Bytes} B，投递 {result.Submissions} 次。");

        async Task<int> Read(Memory<byte> memory, CancellationToken token)
        {
            var pending = device.ReadAsync(input, memory, token);
            if (Interlocked.Increment(ref issued) == 2) ready.SetResult();
            int received = await pending;
            if (received > 0)
            {
                version = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, memory.Span[..received]));
                frameBytes = received;
            }
            return received;
        }
    }

    private static async Task CheckBoardStreamAsync(UsbDevice device, UsbEndpoint input, UsbEndpoint output)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        int submissions = 0, replies = 0, bytes = 0;
        var run = PooledBulkReader.RunAsync(512, 2, Read, Consume, stop.Token);
        try
        {
            Check.Equal(2, submissions);
            await SendVersionAsync(limit.Token);
        }
        catch
        {
            await stop.CancelAsync();
            try { await run; } catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            throw;
        }
        try { await run; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && !limit.IsCancellationRequested) { }
        Check.Equal(3, replies);
        Console.WriteLine($"PASS USB2CANFD: {replies} 条短应答校验通过，共 {bytes} B，深度 2，停止后已排空。");

        Task<int> Read(Memory<byte> buffer, CancellationToken token)
        {
            submissions++;
            return device.ReadAsync(input, buffer, token);
        }

        async ValueTask Consume(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            var version = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, data.Span));
            bytes += data.Length;
            Console.WriteLine($"GET_VERSION #{++replies}: {data.Length} B，{version}");
            if (replies == 3) await stop.CancelAsync();
            else await SendVersionAsync(token);
        }

        async Task SendVersionAsync(CancellationToken token)
        {
            byte[] request = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
            Check.Equal(request.Length, await device.WriteAsync(output, request, token));
        }
    }
}
