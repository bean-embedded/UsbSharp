#if THREAD_PROFILE
using System.Runtime.InteropServices;

// The profiling build takes two snapshots outside the measured interval.
// Each thread has its own Linux clock. New and exited threads remain visible.
internal static class ThreadProfile
{
    internal record Entry(int Tid, long Created, string Name, long Cpu, long Voluntary, long Preempted);
    internal static object? Result;
    private static readonly HashSet<int> callers = [];
    [ThreadStatic] private static int tid;
    [DllImport("libc")] private static extern int gettid();

    // The single consumer loop can change threads across await boundaries.
    internal static void MarkCaller()
    {
        if (tid == 0) tid = gettid();
        callers.Add(tid);
    }

    internal static Dictionary<int, Entry> Sample()
    {
        var entries = new Dictionary<int, Entry>();
        foreach (string dir in Directory.GetDirectories("/proc/self/task"))
        {
            int tid = int.Parse(Path.GetFileName(dir));
            try
            {
                string stat = File.ReadAllText(dir + "/stat");
                int end = stat.LastIndexOf(')');
                string name = stat[(stat.IndexOf('(')+1)..end];
                // starttime (field 22) prevents joining two lifetimes by TID alone.
                long created = long.Parse(stat[(end+2)..].Split(' ')[19]);
                var lines = File.ReadAllLines(dir + "/status");
                long Count(string key) => long.Parse(lines.Single(l => l.StartsWith(key, StringComparison.Ordinal))[key.Length..]);
                // Linux CPUCLOCK_SCHED | CPUCLOCK_PERTHREAD.
                int clock = unchecked((~tid << 3) | 6);
                if (Native.clock_gettime(clock, out var ts) != 0) throw new IOException("Thread CPU clock unavailable");
                entries.Add(tid, new(tid, created, name, ts.seconds * 1_000_000_000 + ts.nanoseconds,
                    Count("voluntary_ctxt_switches:"), Count("nonvoluntary_ctxt_switches:")));
            }
            catch (IOException) when (!Directory.Exists(dir)) { }
        }
        return entries;
    }

    internal static void End(Dictionary<int, Entry> before)
    {
        var after = Sample();
        var rows = new List<object>();
        foreach (var (id, end) in after)
        {
            before.Remove(id, out var start);
            if (start is not null && start.Created != end.Created) throw new IOException("TID reused in window");
            rows.Add(new { tid = id, name = end.Name, caller = callers.Contains(id),
                added = start is null, ns = end.Cpu - (start?.Cpu ?? 0),
                voluntary = end.Voluntary - (start?.Voluntary ?? 0), preempted = end.Preempted - (start?.Preempted ?? 0) });
        }
        Result = new { rows, exited = before.Keys.ToArray() };
        callers.Clear();
    }
}
#endif
