using System.Runtime.ExceptionServices;
using System.Buffers;

namespace UsbSharp.Samples;

internal static class PooledBulkReader
{
    internal const int MaxDepth = 64;
    internal const int MaxRequestedBytes = 64 * 1024 * 1024;

    // read 必须等待原生 I/O 收尾。consume 可在 await 期间借用该切片，任务结束后必须停止访问。
    internal static async Task RunAsync(int blockSize, int depth,
        Func<Memory<byte>, CancellationToken, Task<int>> read,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> consume,
        CancellationToken cancellationToken, ArrayPool<byte>? pool = null)
    {
        if (blockSize <= 0 || depth is < 1 or > MaxDepth || (long)blockSize * depth > MaxRequestedBytes)
            throw new ArgumentOutOfRangeException(nameof(blockSize), "块字节数须为正数，深度为 1～64，请求的缓冲区总计最多 64 MiB。");
        cancellationToken.ThrowIfCancellationRequested();

        pool ??= ArrayPool<byte>.Shared;
        var buffers = new byte[depth][];
        var pending = new Task<int>?[depth];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Exception? failure = null;
        ExceptionDispatchInfo? readFailure = null;
        try
        {
            for (int slot = 0; slot < depth; slot++)
                buffers[slot] = pool.Rent(blockSize);
            for (int slot = 0; slot < depth; slot++)
                Submit(slot);

            int current = 0;
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                int count = await pending[current]!.ConfigureAwait(false);
                pending[current] = null;
                stop.Token.ThrowIfCancellationRequested();
                if (count > 0)
                    await consume(buffers[current].AsMemory(0, count), stop.Token).ConfigureAwait(false);
                // 回调持有切片期间，这个槽不会再次提交。其他槽最多各保留一笔请求。
                Submit(current);
                current = (current + 1) % depth;
            }
        }
        catch (Exception error)
        {
            failure = error;
            if (error is OperationCanceledException && Volatile.Read(ref readFailure) is { } original)
            {
                failure = original.SourceException;
                original.Throw();
            }
            throw;
        }
        finally
        {
            try { await stop.CancelAsync().ConfigureAwait(false); }
            finally
            {
                try { await Task.WhenAll(pending.OfType<Task<int>>()).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch when (failure is not null and not OperationCanceledException) { } // 保留引起退出的原始错误。
                finally
                {
                    foreach (var buffer in buffers)
                        if (buffer is not null) pool.Return(buffer);
                }
            }
        }

        void Submit(int slot)
        {
            stop.Token.ThrowIfCancellationRequested();
            // ArrayPool 的数组可能比请求大。只把本次 I/O 的范围交给库。
            pending[slot] = ReadSlotAsync(buffers[slot].AsMemory(0, blockSize));
        }

        async Task<int> ReadSlotAsync(Memory<byte> buffer)
        {
            try
            {
                int count = await read(buffer, stop.Token).ConfigureAwait(false);
                if ((uint)count > (uint)blockSize)
                    throw new InvalidDataException($"读取返回 {count} B，请求长度为 {blockSize} B。");
                return count;
            }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                Interlocked.CompareExchange(ref readFailure, ExceptionDispatchInfo.Capture(error), null);
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}
