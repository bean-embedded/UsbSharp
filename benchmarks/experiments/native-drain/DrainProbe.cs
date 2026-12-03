using System.Diagnostics;
using System.Text.Json;

namespace UsbSharp.Transfers;

// 每个端点在收尾期间最多有一笔在途。先绑定请求身份，再记录各线程上的单调时间戳。
internal static class DrainProbe
{
    internal enum Point { Callback, NativeEnter, NativeReturn, Terminal, Published }
    private sealed class Row { internal object? Request; internal readonly long[] Ticks = new long[5]; }
    private static readonly Row[] Rows = [new(), new(), new()];
    private static readonly byte[] Pipes = [0x81, 0x83, 0x01];
    private static volatile bool _recording;
    private static long _start, _end;

    internal static void Begin(long start)
    {
        foreach (var row in Rows) { row.Request = null; Array.Clear(row.Ticks); }
        _start = start;
        _recording = true;
    }

    internal static void Mark(byte? pipe, object request, Point point)
    {
        if (!_recording && point != Point.Published) return;
        int index = pipe switch { 0x81 => 0, 0x83 => 1, 0x01 => 2, _ => -1 };
        if (index < 0) return;
        var row = Rows[index];
        if (_recording && point is Point.NativeEnter or Point.Callback)
            Interlocked.CompareExchange(ref row.Request, request, null);
        if (ReferenceEquals(Volatile.Read(ref row.Request), request))
            Interlocked.CompareExchange(ref row.Ticks[(int)point], Stopwatch.GetTimestamp(), 0);
    }

    internal static void End() { _end = Stopwatch.GetTimestamp(); _recording = false; }

    internal static void Print()
    {
        var pipes = Rows.Select((row, i) => new { Pipe = Pipes[i], row.Ticks }).Where(r => r.Ticks.Any(t => t != 0));
        Console.WriteLine("DrainTrace " + JsonSerializer.Serialize(new { Frequency = Stopwatch.Frequency, Start = _start, End = _end, Pipes = pipes }));
    }
}
