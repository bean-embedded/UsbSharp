using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static class BoardLifetimeTests
{
    private const int CancelRounds = 10_000, CloseRounds = 1_000, Depth = 4;
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync(int reopenDelayMs)
    {
        string path = Usb2CanFdBoard.FindSingle().DevicePath;
        var timer = Stopwatch.StartNew();
        int round = 0;
        string phase = "打开板卡";
        try
        {
            var device = UsbDevice.Open(path);
            string firmware;
            try
            {
                var (input, output) = BulkInBenchmarkTests.GetBoardPipes(device);
                firmware = await ReadVersionAsync(device, input, output);
                Console.WriteLine($"USB2CANFD {firmware} | {RuntimeInformation.ProcessArchitecture} | {RuntimeInformation.FrameworkDescription} | 重开间隔 {reopenDelayMs} ms");
                phase = "取消读取";
                var buffer = new TrackedBuffer();
                for (round = 1; round <= CancelRounds; round++)
                {
                    using var source = new CancellationTokenSource();
                    Task<int> read = device.ReadAsync(input, buffer.Memory, source.Token);
                    Check.True(!read.IsCompleted && buffer.IsPinned, "取消前读取应在途且缓冲区已固定。");
                    source.Cancel();
                    try
                    {
                        int received = await read.WaitAsync(Deadline);
                        throw new InvalidOperationException($"预期取消，实际收到了 {received} B。");
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == source.Token) { }
                    Check.True(read.IsCanceled && !buffer.IsPinned, "取消完成后仍有固定缓冲区或任务状态不符。");
                }
            }
            finally { await device.DisposeAsync().AsTask().WaitAsync(Deadline); }
            Console.WriteLine($"PASS {CancelRounds} 次在途读取按原令牌取消。");

            phase = "关闭设备";
            for (round = 1; round <= CloseRounds; round++)
            {
                await Task.Delay(reopenDelayMs);
                await CloseWithPendingReadsAsync(UsbDevice.Open(path));
            }
            Console.WriteLine($"PASS {CloseRounds} 次关闭，每次排空 {Depth} 笔在途读取。");

            phase = "复核版本";
            round = 1;
            await Task.Delay(reopenDelayMs);
            Check.Equal(firmware, await ReadBoardVersionAsync(path));
            Console.WriteLine($"PASS 重开后 GET_VERSION 一致。总用时 {timer.Elapsed.TotalSeconds:F2} 秒。");
        }
        catch (Exception error)
        {
            throw new InvalidOperationException($"{phase}失败（轮次 {round}，用时 {timer.Elapsed.TotalSeconds:F2} 秒）。", error);
        }
    }

    internal static async Task CheckDeviceCompletionWaitAsync(bool completionPort = false, bool packetLengths = false, bool reuseStorage = false, bool systemWorkers = false)
    {
        var path = Usb2CanFdBoard.FindSingle().DevicePath;
        await using var device = UsbDevice.Open(path);
        if (completionPort) device.EnablePipeCompletionPortExperiment(packetLengths, reuseStorage, systemWorkers);
        else device.EnableDeviceCompletionWaitExperiment();
        var (input, output) = BulkInBenchmarkTests.GetBoardPipes(device);
        string firmware = await ReadVersionAsync(device, input, output);
        using var cancelThird = new CancellationTokenSource();
        var buffers = Enumerable.Range(0, Depth).Select(_ => new TrackedBuffer()).ToArray();
        var reads = buffers.Select((buffer, i) => device.ReadAsync(input, buffer.Memory,
            i == 2 ? cancelThird.Token : default)).ToArray();
        Check.True(reads.All(read => !read.IsCompleted) && buffers.All(buffer => buffer.IsPinned));
        cancelThird.Cancel();
        try { await reads[2].WaitAsync(Deadline); throw new InvalidOperationException("第三笔读取没有取消。"); }
        catch (OperationCanceledException e) when (e.CancellationToken == cancelThird.Token) { }
        Check.True(!buffers[2].IsPinned);
        int[] remaining = [0, 1, 3];
        Check.True(remaining.All(i => !reads[i].IsCompleted && buffers[i].IsPinned));
        byte[] command = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
        foreach (int i in remaining)
        {
            Check.Equal(command.Length, await device.WriteAsync(output, command).WaitAsync(Deadline));
            int count = await reads[i].WaitAsync(Deadline);
            Check.Equal(firmware, Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(
                Usb2CanFdProtocol.GetVersion, buffers[i].GetSpan()[..count])));
            Check.True(!buffers[i].IsPinned);
        }
        Console.WriteLine($"PASS 四笔 IN 挂起时第三笔独立取消，队首仍挂起，其余三笔按序读回应答。{firmware}");
    }

    internal static async Task<string> ReadBoardVersionAsync(string path)
    {
        var device = UsbDevice.Open(path);
        try
        {
            var pipes = BulkInBenchmarkTests.GetBoardPipes(device);
            return await ReadVersionAsync(device, pipes.Input, pipes.Output);
        }
        finally { await device.DisposeAsync().AsTask().WaitAsync(Deadline); }
    }

    // 接管已打开的会话。先记录关闭返回时刻，再逐笔核对读取终态。
    internal static async Task<long> CloseWithPendingReadsAsync(UsbDevice device)
    {
        long closed;
        var buffers = new TrackedBuffer[Depth];
        var reads = new Task<int>[Depth];
        try
        {
            var (input, _) = BulkInBenchmarkTests.GetBoardPipes(device);
            for (int i = 0; i < Depth; i++)
            {
                buffers[i] = new TrackedBuffer();
                reads[i] = device.ReadAsync(input, buffers[i].Memory);
            }
            for (int i = 0; i < Depth; i++)
                Check.True(!reads[i].IsCompleted && buffers[i].IsPinned, $"关闭前槽 {i} 应在途且缓冲区已固定。");
        }
        finally
        {
            await device.DisposeAsync().AsTask().WaitAsync(Deadline);
            closed = Stopwatch.GetTimestamp();
        }

        for (int i = 0; i < Depth; i++)
        {
            Check.True(!buffers[i].IsPinned, $"关闭完成后槽 {i} 仍处于固定状态。");
            try
            {
                int received = await reads[i].WaitAsync(Deadline);
                throw new InvalidOperationException($"预期关闭中止读取，实际收到了 {received} B。");
            }
            catch (UsbException error) when (error.NativeErrorCode == NativeConstants.ERROR_OPERATION_ABORTED && error.PipeId == 0x82) { }
        }
        return closed;
    }

    private static async Task<string> ReadVersionAsync(UsbDevice device, UsbEndpoint input, UsbEndpoint output)
    {
        using var limit = new CancellationTokenSource(Deadline);
        byte command = Usb2CanFdProtocol.GetVersion;
        byte[] request = Usb2CanFdProtocol.BuildQuery(command);
        Check.Equal(request.Length, await device.WriteAsync(output, request, limit.Token).WaitAsync(Deadline));
        byte[] reply = new byte[Usb2CanFdProtocol.MaxReplySize];
        int count;
        do { count = await device.ReadAsync(input, reply, limit.Token).WaitAsync(Deadline); } while (count == 0);
        return Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(command, reply.AsSpan(0, count)));
    }

    // 每笔读取独占一个槽。MemoryHandle.Dispose 释放 GCHandle，然后通知 Unpin。
    private sealed class TrackedBuffer : MemoryManager<byte>
    {
        private readonly byte[] _data = new byte[Usb2CanFdProtocol.MaxReplySize];
        private int _pins;
        internal bool IsPinned => Volatile.Read(ref _pins) != 0;
        public override Span<byte> GetSpan() => _data;
        public override unsafe MemoryHandle Pin(int elementIndex = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(elementIndex);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(elementIndex, _data.Length);
            var handle = GCHandle.Alloc(_data, GCHandleType.Pinned);
            Interlocked.Increment(ref _pins);
            return new MemoryHandle((byte*)handle.AddrOfPinnedObject() + elementIndex, handle, this);
        }
        public override void Unpin() => Interlocked.Decrement(ref _pins);
        protected override void Dispose(bool disposing) { }
    }
}
