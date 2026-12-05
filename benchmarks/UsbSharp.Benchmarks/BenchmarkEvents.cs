using System.Diagnostics.Tracing;

namespace UsbSharp.Benchmarks;

[EventSource(Name = "UsbSharp-Benchmark")]
internal sealed class BenchmarkEvents : EventSource
{
    internal static readonly BenchmarkEvents Log = new();

    [Event(1, Level = EventLevel.Informational)]
    public void WindowStart() => WriteEvent(1);

    [Event(2, Level = EventLevel.Informational)]
    public void WindowStop() => WriteEvent(2);

    // ETW records the native thread ID in the event header before the window starts.
    [Event(3, Level = EventLevel.Informational)]
    public void SessionOwner() => WriteEvent(3);
}
