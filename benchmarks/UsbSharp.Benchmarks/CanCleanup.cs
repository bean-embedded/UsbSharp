namespace UsbSharp.Benchmarks;

// 单轮测试的主错误保持在首位，每个额外失败带有对应的收尾步骤。
internal sealed class CanCleanup
{
    internal Exception? Primary { get; set; }
    private readonly List<Exception> _errors = [];

    internal static async Task<T> RunAsync<T>(Func<Task<T>> run, Func<CanCleanup, Task> cleanup)
    {
        var errors = new CanCleanup();
        try { return await run(); }
        catch (Exception error) { errors.Primary = error; throw; }
        finally
        {
            await errors.TryAsync("收尾", () => cleanup(errors));
            errors.ThrowIfFailed();
        }
    }

    internal async Task TryAsync(string step, Func<Task> action)
    {
        try { await action(); }
        catch (Exception error) { Add(step, error); }
    }

    internal async Task DrainAsync(string pipe, Task<int>? task, CancellationToken stop)
    {
        if (task is null) return;
        try { await task; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && task.IsCanceled) { }
        catch (Exception error) { Add($"排空 {pipe}", error); }
    }

    private void Add(string step, Exception error)
    {
        // 测量循环可能已观察过同一笔传输的异常。
        if (!ReferenceEquals(error, Primary)) _errors.Add(new IOException($"{step}失败，{error.Message}", error));
    }

    internal void ThrowIfFailed()
    {
        if (_errors.Count == 0) return;
        if (Primary is not null) _errors.Insert(0, Primary);
        throw new AggregateException(Primary is null ? "基准收尾失败。" : "基准失败，首项为触发退出的错误，其余为收尾错误。", _errors);
    }
}
