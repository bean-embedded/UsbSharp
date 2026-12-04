using System.Diagnostics;
using System.Text.Json;

namespace UsbSharp.Transfers;

// 临时计时构建用。深度一的查询在收到应答后才发下一笔 OUT。
internal sealed class OutSample
{
    internal static OutSample? Active;
    private object? _request;
    internal long Start, Resume;
    private long _submitted, _confirmed, _published;
    private bool _immediate;

    internal static void Submitted(object request, byte pipe, bool immediate, int error)
    {
        var row = Volatile.Read(ref Active);
        if (row is null || pipe != 0x02) return;
        row._submitted = Stopwatch.GetTimestamp();
        if (row._request is not null || (!immediate && error != 997)) throw new InvalidDataException("OUT 提交状态无效。");
        row._request = request;
        row._immediate = immediate;
    }

    internal static void Confirmed(object request)
    {
        var row = Volatile.Read(ref Active);
        if (row is not null && ReferenceEquals(row._request, request)) row._confirmed = Stopwatch.GetTimestamp();
    }

    internal static void Publishing(object request)
    {
        var row = Volatile.Read(ref Active);
        if (row is not null && ReferenceEquals(row._request, request)) row._published = Stopwatch.GetTimestamp();
    }

    internal void Resumed(long start, long resume)
    {
        Start = start;
        Resume = resume;
        _request = null;
        Volatile.Write(ref Active, null);
    }

    internal static OutSample?[] Select(int pair, int round, int count)
    {
        var selected = new OutSample?[count];
        var random = new Random(100 * pair + round);
        for (int i = 0; i < count; i += 8) selected[i + random.Next(8)] = new();
        return selected;
    }

    internal static void Save(OutSample?[] selected, long[] tripTicks, int round)
    {
        string file = Path.Combine(Environment.GetEnvironmentVariable("USB_OUT_REPORT")!, $"{round}.jsonl");
        using var writer = File.CreateText(file);
        for (int i = 0; i < selected.Length; ++i)
        {
            long trip = tripTicks[i];
            if (selected[i] is not { } r) { writer.WriteLine($"[{trip}]"); continue; }
            // 同步返回成功时提交方已看到终态。两条路径均再查询一次完成字节数。
            long terminal = r._immediate ? r._submitted : r._confirmed;
            if (!(r.Start > 0 && r.Start <= r._submitted && r._submitted <= r._confirmed &&
                r._confirmed <= r._published && r._published <= r.Resume && r.Resume - r.Start <= trip))
                throw new InvalidDataException($"第 {i} 笔 OUT 时序不完整。");
            writer.WriteLine(JsonSerializer.Serialize(new long[] { trip, r._immediate ? 1 : 0, r.Start,
                r._submitted-r.Start, terminal-r.Start, r._published-r.Start, r.Resume-r.Start, r._confirmed-r.Start }));
        }
    }
}
