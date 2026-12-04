#:property PublishAot=false
#:package Microsoft.Diagnostics.Tracing.TraceEvent@4.0.2
using Microsoft.Diagnostics.Tracing.Etlx;
using System.Text.Json;

if (args.Length != 1) return 2;
string scratch = Path.Combine(Path.GetTempPath(), $"public-read-{Guid.NewGuid():N}.etlx");
try
{
    TraceLog.CreateFromEventPipeDataFile(Path.GetFullPath(args[0]), scratch);
    using var trace = new TraceLog(scratch);
    var stacks = new Dictionary<string, int>();
    var providers = new HashSet<string>();
    int round = 0, stops = 0, pid = -1, samples = 0;
    bool collecting = false;
    foreach (var entry in trace.Events)
    {
        if (entry.ProviderName == "UsbSharp-Benchmark")
        {
            if ((int)entry.ID == 1) { round++; collecting = round == 2; pid = entry.ProcessID; }
            else if ((int)entry.ID == 2) { collecting = false; stops++; }
            continue;
        }
        if (!collecting || entry.ProcessID != pid) continue;
        providers.Add(entry.ProviderName);
        if (entry.ProviderName != "Microsoft-DotNETCore-SampleProfiler") continue;
        samples++;
        List<string> frames = [];
        bool projectFrame = false;
        for (var f = entry.CallStack(); f is not null; f = f.Caller)
        {
            string name = f.CodeAddress.FullMethodName;
            if (string.IsNullOrEmpty(name)) continue;
            int paren = name.IndexOf('(');
            if (paren >= 0) name = name[..paren];
            if (frames.Count < 14) frames.Add(name);
            if (name.StartsWith("UsbSharp.")) projectFrame = true;
        }
        if (projectFrame && frames.Count > 0)
        {
            string path = string.Join(" <- ", frames);
            stacks[path] = stacks.GetValueOrDefault(path) + 1;
        }
    }
    if (round != 2 || stops != 2 || samples == 0 || trace.EventsLost != 0) throw new InvalidDataException($"windows={round}/{stops}, samples={samples}, lost={trace.EventsLost}, providers={string.Join(',',providers)}");
    Console.WriteLine(JsonSerializer.Serialize(new { Samples = samples, WithUsbSharpFrame = stacks.Values.Sum(),
        Stacks = stacks.OrderByDescending(x => x.Value).Take(10).Select(x => new { x.Value, LeafToRoot=x.Key }) }));
    return 0;
}
finally { File.Delete(scratch); }
