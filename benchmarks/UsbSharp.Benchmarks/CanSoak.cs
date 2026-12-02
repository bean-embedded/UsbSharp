using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

internal sealed record SoakSample(int Handles, long PrivateBytes, long ManagedBytes)
{
    internal static SoakSample Read(Process process)
    {
        process.Refresh();
        return new(process.HandleCount, process.PrivateMemorySize64, GC.GetTotalMemory(false));
    }

    // 排除首轮的运行时初始化，用不重叠的头三轮和尾三轮抵消单次 GC 或句柄尖峰。
    internal static SoakSample? MedianChange(IReadOnlyList<SoakSample> closed)
    {
        if (closed.Count < 7) return null;
        long Change(Func<SoakSample, long> value)
        {
            long Median(IEnumerable<SoakSample> samples) => samples.Select(value).Order().ElementAt(1);
            return Median(closed.TakeLast(3)) - Median(closed.Skip(1).Take(3));
        }
        return new((int)Change(s => s.Handles), Change(s => s.PrivateBytes), Change(s => s.ManagedBytes));
    }
}

internal static class CanSoak
{
    internal static async Task RunAsync(string path, int cycles, int seconds, CancellationToken token,
        Func<CancellationToken, Task<CanRun>> run)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cycles, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cycles, 1440);
        ArgumentOutOfRangeException.ThrowIfLessThan(seconds, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(seconds, 300);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(file) { AutoFlush = true };
        using var process = Process.GetCurrentProcess();
        var elapsed = Stopwatch.StartNew();
        int cycle = 0;
        long verified = 0;
        var closed = new List<SoakSample>(cycles);
        CanRun? first = null;
        TimeSpan period = TimeSpan.FromSeconds(5);
        void Record(string kind, object data) => writer.WriteLine(JsonSerializer.Serialize(new
        {
            Kind = kind, Cycle = cycle, ElapsedSeconds = elapsed.Elapsed.TotalSeconds, Data = data
        }));
        Record("Started", new
        {
            Schema = 1, StartedUtc = DateTimeOffset.UtcNow, Cycles = cycles, SecondsPerCycle = seconds,
            Window = 14, RawIo = false, SampleSeconds = period.TotalSeconds,
            LibraryVersion = typeof(UsbDevice).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(), RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription, Resources = SoakSample.Read(process)
        });
        try
        {
            while (cycle < cycles)
            {
                token.ThrowIfCancellationRequested();
                cycle++;
                Console.WriteLine($"长稳回环 {cycle}/{cycles}");
                Record("CycleStarted", new { });
                var result = await SampleCycleAsync(run, period, () => Record("Sampling", SoakSample.Read(process)), token);
                result.CheckMeasurement();
                first ??= result;
                if (!first.SameLoad(result)) throw new InvalidDataException("本轮固件或回环配置与首轮不同。");
                var resources = SoakSample.Read(process);
                closed.Add(resources);
                verified += result.RxVerified;
                Record("Closed", new { Resources = resources, Result = result });
            }
            token.ThrowIfCancellationRequested();
            Record("Completed", new { Cycles = closed.Count, VerifiedFrames = verified, MedianChangeAfterClose = SoakSample.MedianChange(closed) });
        }
        catch (Exception error)
        {
            string kind = error is OperationCanceledException && token.IsCancellationRequested ? "Cancelled" : "Failed";
            Record(kind, new { CompletedCycles = closed.Count, VerifiedFrames = verified, Error = error.Message });
            throw;
        }
    }

    private static async Task<CanRun> SampleCycleAsync(Func<CancellationToken, Task<CanRun>> run,
        TimeSpan period, Action sample, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var timer = new PeriodicTimer(period);
        var work = run(stop.Token);
        try
        {
            while (!work.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync().AsTask();
                if (await Task.WhenAny(work, tick) == work) break;
                await tick;
                sample();
            }
        }
        catch
        {
            // 采样或落盘失败时仍须等板卡恢复配置和设备关闭。
            await stop.CancelAsync();
            try { await work; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            throw;
        }
        return await work;
    }
}
