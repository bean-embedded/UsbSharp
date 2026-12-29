#if FIXED_STUDY
using System.Diagnostics;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Linux;

// B and C run both windows on one dedicated, unpinned native thread. Only
// C can block on publication notifications without registering a continuation.
internal sealed class Consumer
{
    private readonly UsbfsCompletionSignal? signal;
    private int managedId;
    internal int Tid { get; private set; }
    internal string Mode { get; } = AppContext.GetData("LinuxPerf.Consumer") as string ?? "";
    internal bool Fixed => Mode != "A";

    internal Consumer(UsbDevice device)
    {
        if (Mode is not ("A" or "B" or "C") ||
            !AppContext.TryGetSwitch("UsbSharp.Linux.ExperimentalDirectSubmit", out bool direct) || !direct)
            throw new ArgumentException("Expected direct submission and a consumer mode");
        if (Mode == "C") signal = device.EnableCompletionSignal();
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

    internal int Result(Task<int> task)
    {
        if (signal is not null)
            while (!task.IsCompleted) Wait();
        return task.GetAwaiter().GetResult();
    }

    internal void WaitForAny(Task<int> head, Task<int> status, Task<int>? write)
    {
        if (signal is null)
        {
            var pending = write is null ? Task.WhenAny(head, status) : Task.WhenAny(head, status, write);
            pending.GetAwaiter().GetResult();
            return;
        }
        while (!head.IsCompleted && !status.IsCompleted && write?.IsCompleted != true) Wait();
    }

    internal void Drain(Task<int>[] pending)
    {
        if (signal is null)
        {
            ((Task)Task.WhenAll(pending)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing).GetAwaiter().GetResult();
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
