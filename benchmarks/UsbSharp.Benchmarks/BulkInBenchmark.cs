using System.Diagnostics;

namespace UsbSharp.Benchmarks;

internal sealed record BulkInResult(long Bytes, long Reads, long EmptyReads, long Submissions,
    double WindowSeconds, double DrainMilliseconds, long ProcessAllocatedBytes, double ProcessCpuMilliseconds,
    int LatencySamples, double? P50Milliseconds, double? P95Milliseconds, double? P99Milliseconds)
{
    public double MiBPerSecond => Bytes / WindowSeconds / (1024 * 1024);
}

internal static class BulkInBenchmark
{
    internal const int MaxDepth = 64;
    internal const int BufferBudget = 64 * 1024 * 1024;
    private const int SamplesPerSlot = 4096;

    private sealed class Slot(int blockSize)
    {
        internal readonly byte[] Buffer = new byte[blockSize];
        internal readonly long[] LatencyTicks = new long[SamplesPerSlot];
        internal long Bytes, Reads, EmptyReads, Submissions;
        internal int Samples;
    }

    internal static async Task<BulkInResult> MeasureAsync(int blockSize, int depth, TimeSpan duration,
        Func<Memory<byte>, CancellationToken, Task<int>> read, CancellationToken cancellationToken)
    {
        if (depth is < 1 or > MaxDepth || blockSize <= 0 || (long)blockSize * depth > BufferBudget)
            throw new ArgumentOutOfRangeException(nameof(depth), "深度应为 1～64，块大小应为正数，缓冲区总计最多 64 MiB。");
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(duration));
        cancellationToken.ThrowIfCancellationRequested();

        var slots = Enumerable.Range(0, depth).Select(_ => new Slot(blockSize)).ToArray();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var process = Process.GetCurrentProcess();
        var start = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        long windowTicks = (long)Math.Ceiling(duration.TotalSeconds * Stopwatch.Frequency);
        Task[] workers = slots.Select(RunSlotAsync).ToArray();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var cpuBefore = process.TotalProcessorTime;
        long started = Stopwatch.GetTimestamp();
        stop.CancelAfter(duration);
        start.SetResult(started + windowTicks);
        await Task.WhenAll(workers).ConfigureAwait(false);
        var wall = Stopwatch.GetElapsedTime(started);
        var cpu = process.TotalProcessorTime - cpuBefore;
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        cancellationToken.ThrowIfCancellationRequested();

        long[] samples = slots.SelectMany(s => s.LatencyTicks.Take(s.Samples)).Order().ToArray();
        double? Percentile(double p) => samples.Length == 0 ? null :
            1000.0 * samples[(int)Math.Ceiling(samples.Length * p) - 1] / Stopwatch.Frequency;
        return new(slots.Sum(s => s.Bytes), slots.Sum(s => s.Reads), slots.Sum(s => s.EmptyReads),
            slots.Sum(s => s.Submissions), duration.TotalSeconds, Math.Max(0, (wall - duration).TotalMilliseconds),
            allocated, cpu.TotalMilliseconds, samples.Length, Percentile(.50), Percentile(.95), Percentile(.99));

        async Task RunSlotAsync(Slot slot)
        {
            long cutoff = await start.Task.ConfigureAwait(false);
            var token = stop.Token;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    long before = Stopwatch.GetTimestamp();
                    if (before >= cutoff) break;
                    slot.Submissions++;
                    int actual = await read(slot.Buffer, token).ConfigureAwait(false);
                    long after = Stopwatch.GetTimestamp();
                    if ((uint)actual > slot.Buffer.Length)
                        throw new InvalidDataException($"读取返回 {actual} B，缓冲区为 {slot.Buffer.Length} B。");
                    if (after >= cutoff || token.IsCancellationRequested) break;
                    slot.Bytes += actual;
                    slot.Reads++;
                    if (actual == 0) slot.EmptyReads++;
                    if (slot.Samples < slot.LatencyTicks.Length)
                        slot.LatencyTicks[slot.Samples++] = after - before;
                }
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token) { }
            catch
            {
                // 任一槽失败都要唤醒其他仍在等数据的槽。外层 WhenAll 等所有原读取结束。
                stop.Cancel();
                throw;
            }
        }
    }
}
