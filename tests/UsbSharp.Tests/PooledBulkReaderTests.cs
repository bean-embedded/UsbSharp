using System.Buffers;
using System.Threading.Channels;
using UsbSharp.Samples;

internal static class PooledBulkReaderTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Streaming: 后槽失败取消首槽并保留原异常", () => LaterSlotFailure().GetAwaiter().GetResult()),
        ("Streaming: 按投递顺序消费短块，归还前保持缓冲区有效", () => OrderedBackpressure().GetAwaiter().GetResult()),
        ("Streaming: 消费失败后等待挂起读取结束，再归还所有槽", () => ConsumerFailure().GetAwaiter().GetResult()),
    ];

    private static async Task LaterSlotFailure()
    {
        var pool = new TrackingPool();
        var failure = new IOException("第二槽读取失败");
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int submitted = 0;
        async Task<int> Read(Memory<byte> buffer, CancellationToken token)
        {
            if (++submitted == 2) throw failure;
            using var registration = token.Register(() => cancelled.SetResult());
            await drained.Task;
            token.ThrowIfCancellationRequested();
            return 0;
        }
        var run = PooledBulkReader.RunAsync(8, 2, Read, (_, _) => ValueTask.CompletedTask, default, pool);
        try
        {
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check.True(!run.IsCompleted && pool.Returned == 0);
        }
        finally { drained.SetResult(); }
        try { await run.WaitAsync(TimeSpan.FromSeconds(5)); throw new Exception("应返回读取错误"); }
        catch (IOException e) { Check.True(ReferenceEquals(failure, e)); }
        Check.Equal(2, pool.Returned);
    }

    private static async Task OrderedBackpressure()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
        var pool = new TrackingPool();
        var reads = Channel.CreateUnbounded<(Memory<byte> Buffer, TaskCompletionSource<int> Completion)>();
        var consumed = Channel.CreateUnbounded<byte>();
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = PooledBulkReader.RunAsync(8, 2, Read, Consume, stop.Token, pool);
        try
        {
            var first = await reads.Reader.ReadAsync(limit.Token);
            var second = await reads.Reader.ReadAsync(limit.Token);
            Check.Equal(8, first.Buffer.Length);
            Check.Equal(8, second.Buffer.Length);
            Check.True(!first.Buffer.Equals(second.Buffer));
            second.Buffer.Span[0] = 2;
            second.Completion.SetResult(1);
            Check.True(!consumed.Reader.TryRead(out _));
            first.Buffer.Span[0] = 1;
            first.Completion.SetResult(1);
            Check.Equal((byte)1, await consumed.Reader.ReadAsync(limit.Token));
            Check.True(!reads.Reader.TryRead(out _));
            Check.Equal(0, pool.Returned);
            releaseFirst.SetResult();
            var third = await reads.Reader.ReadAsync(limit.Token);
            Check.True(first.Buffer.Equals(third.Buffer));
            Check.Equal((byte)2, await consumed.Reader.ReadAsync(limit.Token));
            // 零字节读取也释放同一槽，但不调用消费回调。
            var fourth = await reads.Reader.ReadAsync(limit.Token);
            third.Completion.SetResult(0);
            var fifth = await reads.Reader.ReadAsync(limit.Token);
            Check.True(first.Buffer.Equals(fifth.Buffer));
            Check.True(!consumed.Reader.TryRead(out _));
            Check.True(second.Buffer.Equals(fourth.Buffer));
        }
        finally
        {
            await stop.CancelAsync();
            try { await run.WaitAsync(limit.Token); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested && !limit.IsCancellationRequested) { }
        }
        Check.Equal(2, pool.Returned);

        async Task<int> Read(Memory<byte> buffer, CancellationToken token)
        {
            var source = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Writer.TryWrite((buffer, source));
            return await source.Task.WaitAsync(token);
        }

        async ValueTask Consume(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            Check.Equal(1, data.Length);
            byte value = data.Span[0];
            consumed.Writer.TryWrite(value);
            if (value == 1)
            {
                await releaseFirst.Task.WaitAsync(token);
                Check.Equal(value, data.Span[0]);
            }
        }
    }

    private static async Task ConsumerFailure()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pool = new TrackingPool();
        var cancelObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidDataException("模拟消费失败");
        int submitted = 0;
        var run = PooledBulkReader.RunAsync(8, 2, Read, (_, _) => throw failure, limit.Token, pool);
        try
        {
            await cancelObserved.Task.WaitAsync(limit.Token);
            Check.Equal(0, pool.Returned);
            Check.True(!run.IsCompleted);
        }
        finally { releaseRead.TrySetResult(); }
        try { await run.WaitAsync(limit.Token); throw new InvalidOperationException("预期消费异常。"); }
        catch (InvalidDataException error) { Check.True(ReferenceEquals(failure, error)); }
        Check.Equal(2, pool.Returned);

        async Task<int> Read(Memory<byte> buffer, CancellationToken token)
        {
            if (++submitted == 1) return 1;
            using var registration = token.Register(() => cancelObserved.TrySetResult());
            await releaseRead.Task.WaitAsync(limit.Token);
            Check.Equal(0, pool.Returned);
            buffer.Span[0] = 5;
            token.ThrowIfCancellationRequested();
            return 0;
        }
    }

    private sealed class TrackingPool : ArrayPool<byte>
    {
        private readonly HashSet<byte[]> _rented = [];
        private int _returned;
        internal int Returned => Volatile.Read(ref _returned);

        public override byte[] Rent(int minimumLength)
        {
            var buffer = new byte[minimumLength + 8];
            _rented.Add(buffer);
            return buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            Check.True(_rented.Remove(array), "重复归还或不是此池的缓冲区。");
            Interlocked.Increment(ref _returned);
        }
    }
}
