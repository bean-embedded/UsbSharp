using System.Runtime.InteropServices;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

internal sealed class FixedConsumerSignal : CompletionSignal, IDisposable
{
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _alarmGate = new();
    private bool _disposed;
    internal FixedConsumerProbe? Probe { get; } = Environment.GetEnvironmentVariable("USBSHARP_CONSUMER_TID") == "1" ? new() : null;

    internal Task<T> Run<T>(Func<Task<T>> measure) => Task.Factory.StartNew(() =>
    {
        Probe?.Start();
        return measure();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();

    internal override void Notify() => _ready.Set();

    // The consumer keeps its OS thread even when an idle endpoint has nothing to report.
    internal override ValueTask<byte> WaitAsync(CancellationToken token)
    {
        using var registration = token.CanBeCanceled ? WakeOnCancellation(token) : default;
        token.ThrowIfCancellationRequested();
        _ready.WaitOne();
        token.ThrowIfCancellationRequested();
        return new((byte)0);
    }

    internal bool TryWait(int milliseconds) => _ready.WaitOne(milliseconds);

    internal override void Watch(Task alarm)
    {
        // A delayed timer continuation can outlive the window. Only this callback races Dispose.
        var awaiter = alarm.ConfigureAwait(false).GetAwaiter();
        if (awaiter.IsCompleted) WakeForAlarm();
        else awaiter.UnsafeOnCompleted(WakeForAlarm);
    }

    private void WakeForAlarm()
    {
        lock (_alarmGate) if (!_disposed) Notify();
    }

    public void Dispose()
    {
        lock (_alarmGate)
        {
            _disposed = true;
            _ready.Dispose();
        }
    }
}

internal sealed class FixedConsumerProbe
{
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    private uint _tid;
    private int _checks;

    internal void Start()
    {
        if (Thread.CurrentThread.IsThreadPoolThread) throw new InvalidOperationException("消费者仍在线程池运行。");
        _tid = GetCurrentThreadId();
    }

    internal void Check()
    {
        if (GetCurrentThreadId() != _tid) throw new InvalidOperationException("消费循环切换到了另一个原生线程。");
        _checks++;
    }

    internal void Report()
    {
        Check();
        Console.WriteLine("FixedConsumerTid=" + JsonSerializer.Serialize(new { Tid = _tid, Checks = _checks }));
    }
}
