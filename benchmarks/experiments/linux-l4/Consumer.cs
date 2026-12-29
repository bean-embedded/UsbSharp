#if FIXED_STUDY
using System.Diagnostics;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Linux;

// B, C and R run on one dedicated thread. C and R share the same retained signal.
internal sealed class Consumer
{
    private readonly UsbfsCompletionSignal? signal;
    private int managedId;
    internal int Tid { get; private set; }
    internal string Mode { get; } = AppContext.GetData("LinuxPerf.Consumer") as string ?? "";
    internal bool Fixed => Mode != "A";

    internal Consumer(UsbDevice device)
    {
        if (Mode is not ("A" or "B" or "C" or "R") ||
            !AppContext.TryGetSwitch("UsbSharp.Linux.ExperimentalDirectSubmit", out bool direct) || !direct)
            throw new ArgumentException("Expected direct submission and a consumer mode");
        if (Mode is "C" or "R") signal = device.EnableCompletionSignal();
    }

    [DllImport("libc")] private static extern int gettid();

    internal Task Run(Func<Task> measure)
    {
        if (!Fixed) return measure();
        return Task.Factory.StartNew(() =>
        {
            Thread.CurrentThread.Name = "LinuxPerf fixed";
            managedId = Environment.CurrentManagedThreadId;
            Tid = gettid();
            var result = measure();
            if (!result.IsCompleted) throw new InvalidOperationException("Consumer yielded to the pool");
            result.GetAwaiter().GetResult();
            CheckThread();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Conditional("THREAD_PROFILE")]
    internal void CheckThread()
    {
        if (Fixed && (Environment.CurrentManagedThreadId != managedId || Tid != gettid()))
            throw new InvalidOperationException("Consumer changed OS thread");
    }

    internal int Result(Task<int> task) => Result(new PipeOperation(task));

    internal int Result(PipeOperation task)
    {
        if (signal is not null)
            while (!task.IsCompleted) Wait();
        return task.Take();
    }

    internal void WaitForAny(PipeOperation head, PipeOperation status, PipeOperation? write)
    {
        if (signal is null)
        {
            var pending = write is null ? Task.WhenAny(head.Task, status.Task) : Task.WhenAny(head.Task, status.Task, write.Value.Task);
            pending.GetAwaiter().GetResult();
            return;
        }
        while (!head.IsCompleted && !status.IsCompleted && write?.IsCompleted != true) Wait();
    }

    internal void Drain(PipeOperation[] pending)
    {
        if (signal is null)
        {
            ((Task)Task.WhenAll(pending.Select(op => op.Task))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
            return;
        }
        foreach (var task in pending)
            while (!task.IsCompleted) Wait();
    }

    private void Wait()
    {
        if (!signal!.Wait(30000)) throw new TimeoutException("Missing terminal notification");
    }
}
#endif
