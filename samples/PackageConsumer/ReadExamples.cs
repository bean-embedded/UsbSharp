using UsbSharp;

// 这些方法直接编译进仓库外的包消费项目，使用者可以自行提供端点和目标 Stream。
internal static class ReadExamples
{
    internal static Task<int> ReadOnceAsync(UsbDevice device, UsbEndpoint input, Memory<byte> buffer, CancellationToken stop)
        => device.ReadAsync(input, buffer, stop);

    internal static async Task CopyInputAsync(UsbDevice device, UsbEndpoint input, Stream destination, CancellationToken stop)
    {
        await using var reader = device.OpenReadSession(input, blockSize: 4096, depth: 4);
        while (true)
        {
            using var block = await reader.ReadAsync(stop);
            await destination.WriteAsync(block.Data, stop);
        }
    }
}
