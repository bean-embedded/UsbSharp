#:property PublishAot=false
#:package Microsoft.Diagnostics.Tracing.TraceEvent@4.0.2
using System.Text.Json;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Symbols;

// One ETL per benchmark process. Read the hot row from that capture for both PID and transfer count.
if (args.Length is < 2 or > 3) { Console.Error.WriteLine("report.cs <capture.etl> <diagnostic.jsonl> [hot-stacks.json.gz]"); return 2; }
var rows = File.ReadLines(args[1]).Skip(1).Select(s => JsonSerializer.Deserialize<JsonElement>(s));
var row = rows.Single(r => r.GetProperty("hot").GetBoolean() && r.GetProperty("etl").GetString() == Path.GetFileName(args[0]));
int pid = row.GetProperty("pid").GetInt32();
var result = row.GetProperty("result");
int transfers = result.GetProperty("WindowTransfers").GetInt32();
double processUs = result.GetProperty("ProcessCpuMilliseconds").GetDouble() * 1000 / transfers;
var provider = new Guid("dd2d0049-3f28-52d4-e8fe-a34af1177d99");
if (transfers <= 0) throw new InvalidDataException("Invalid window denominator");
using var trace = TraceLog.OpenOrConvert(Path.GetFullPath(args[0]), new TraceLogOptions { ConversionLog = Console.Error });
if (trace.EventsLost != 0) throw new InvalidDataException($"Lost {trace.EventsLost} ETW events");
var markers = trace.Events.Where(e => e.ProcessID == pid && e.ProviderGuid == provider && (int)e.ID is 1 or 2)
    .Select(e => (Id: (int)e.ID, Time: e.TimeStampRelativeMSec)).ToArray();
if (!markers.Select(m => m.Id).SequenceEqual([1, 2, 1, 2])) throw new InvalidDataException("Expected two complete windows for the recorded PID");
var (start, end) = (markers[2].Time, markers[3].Time);
if (Math.Abs(end - start - result.GetProperty("ElapsedSeconds").GetDouble() * 1000) > 100)
    throw new InvalidDataException("Unexpected hot window duration");
var events = trace.Events.FilterByTime(start, end);
var stacks = new Dictionary<CallStackIndex, int>();
var threads = new Dictionary<int, int>();
bool countSwitches = row.TryGetProperty("spin", out _);
long blocked = 0, readied = 0, switchedIn = 0;
int nonProcess = 0;
foreach (var entry in events)
{
    if (entry.TimeStampRelativeMSec >= end) continue;
    if (countSwitches)
    {
        if (entry is CSwitchTraceData sw)
        {
            if (sw.NewProcessID == pid) switchedIn++;
            if (sw.OldThreadState == System.Diagnostics.ThreadState.Wait &&
                trace.Threads.GetThread(sw.OldThreadID, sw.TimeStampRelativeMSec)?.Process.ProcessID == pid) blocked++;
        }
        else if (entry is DispatcherReadyThreadTraceData ready &&
            trace.Threads.GetThread(ready.AwakenedThreadID, ready.TimeStampRelativeMSec)?.Process.ProcessID == pid) readied++;
    }
    if (entry.ProcessID != pid || entry is not SampledProfileTraceData sample) continue;
    if (sample.NonProcess) { nonProcess++; continue; }
    if (sample.Count != 1) throw new InvalidDataException($"Unexpected CPU sample weight {sample.Count}");
    var index = sample.CallStackIndex();
    stacks[index] = stacks.GetValueOrDefault(index) + 1;
    threads[sample.ThreadID] = threads.GetValueOrDefault(sample.ThreadID) + 1;
}
int samples = stacks.Values.Sum();
double intervalUs = trace.SampleProfileInterval.TotalMicroseconds;
if (samples == 0 || intervalUs <= 0) throw new InvalidDataException("No timed kernel profile samples");
// JIT method names come from CLR events. Resolve native frames using a symbol cache when configured.
string? symbolPath = Environment.GetEnvironmentVariable("_NT_SYMBOL_PATH");
if (!string.IsNullOrEmpty(symbolPath))
{
    using var symbols = new SymbolReader(Console.Error, symbolPath);
    var used = new Dictionary<ModuleFileIndex, TraceModuleFile>();
    foreach (var index in stacks.Keys.Where(i => i != CallStackIndex.Invalid))
        for (var stack = trace.CallStacks[index]; stack != null; stack = stack.Caller)
            if (stack.CodeAddress.ModuleFile is { } module && module.Name.ToLowerInvariant() is "ntdll" or "ntoskrnl" or "coreclr" or "kernelbase" or "winusb")
                used.TryAdd(module.ModuleFileIndex, module);
    foreach (var module in used.Values)
        trace.CodeAddresses.LookupSymbolsForModule(symbols, module);
}
var totals = new Dictionary<string, int>();
var paths = new Dictionary<(string Group, string Stack), int>();
int withStack = 0;
foreach (var (index, count) in stacks)
{
    var frames = new List<string>();
    if (index != CallStackIndex.Invalid)
    {
        withStack += count;
        for (var stack = trace.CallStacks[index]; stack != null; stack = stack.Caller)
        {
            var address = stack.CodeAddress;
            frames.Add(address.FullMethodName.Length > 0 ? address.FullMethodName : (address.ModuleName + "!?"));
        }
    }
    string group = Classify(frames);
    string signature = string.Join(" <- ", frames); // leaf first
    totals[group] = totals.GetValueOrDefault(group) + count;
    var key = (group, signature);
    paths[key] = paths.GetValueOrDefault(key) + count;
}
if (args.Length == 3)
{
    using var file = new FileStream(args[2], FileMode.CreateNew);
    using var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Optimal);
    JsonSerializer.Serialize(gzip, paths.Select(p => new { p.Key.Group, p.Key.Stack, Samples = p.Value }));
}
if (countSwitches && (blocked == 0 || readied == 0 || switchedIn == 0))
    throw new InvalidDataException("Missing scheduler events in spin diagnostic window");
double sampledUs = samples * intervalUs / transfers;
Console.WriteLine(JsonSerializer.Serialize(new { pid, Mode = row.GetProperty("mode").GetString(), Block = row.GetProperty("block").GetInt32(),
    Transfers = transfers, StartMs = start, EndMs = end, IntervalUs = intervalUs, Samples = samples, WithStack = withStack,
    Scheduler = countSwitches ? new { Blocked = blocked, Readied = readied, SwitchedIn = switchedIn } : null,
    NonProcess = nonProcess, EventsLost = trace.EventsLost, Threads = threads, SampledUs = sampledUs, ProcessUs = processUs,
    ResidualUs = processUs - sampledUs, Groups = totals.ToDictionary(g => g.Key, g => new { Samples = g.Value,
        Us = g.Value * intervalUs / transfers, Top = paths.Where(p => p.Key.Group == g.Key).OrderByDescending(p => p.Value)
            .Take(3).Select(p => new { p.Key.Stack, Samples = p.Value }) }) }));
return 0;

// Walk leaf -> caller. Take the first specific frame. Generic worker dispatch is a fallback;
// its presence under an async method alone does not make the whole stack scheduling overhead.
static string Classify(List<string> frames)
{
    if (frames.Any(f => f.Contains("ThreadNative_SpinWait")) && frames.Any(f => f.Contains("LowLevelLifoSemaphore.Wait"))) return "worker-spin";
    foreach (var f in frames)
    {
        if (f.Contains("LowLevelLifoSemaphore.Wait") || f.Contains("LowLevelLifoSemaphore.Block(")) return "worker-semaphore";
        if (f.Contains(".Pin(") || f.Contains(".Unpin(") || f.Contains("OverlappedRequest..ctor") || f.Contains(".ReleaseResources(")) return "request-storage";
        if (f.Contains("WinUsb_ReadPipe") || f.Contains("WinUsb_WritePipe") || f.Contains(".Submit(") && f.Contains("MultiEndpointSession") ||
            f.Contains("OverlappedRequest.Start") || f.Contains("UsbDevice.ReadAsync") || f.Contains("UsbDevice.WriteAsync")) return "submission";
        if (f.Contains("WinUsb_GetCurrentAlternateSetting")) return "alternate-setting";
        if (f.Contains("WhenAny") || f.Contains("CompleteOnInvokePromise") || f.Contains("WaitForReadOrControl")) return "caller-whenany";
        if (f.Contains("TrySetResult") || f.Contains("FinishContinuations") || f.Contains("RunContinuations") || f.Contains("AwaitTaskContinuation") ||
            f.Contains("ThreadPoolWorkQueue.Enqueue") || f.Contains("Task.ScheduleAndStart")) return "publish-schedule";
        if (f.Contains("OverlappedRequest.OnSignal") || f.Contains("OverlappedRequest.TryComplete") || f.Contains("OverlappedRequest.Finish") ||
            f.Contains("WinUsb_GetOverlappedResult") || f.Contains("MultiEndpointSession") && f.Contains(".Result(")) return "native-completion";
        if (f.Contains("PipeEventPool") || f.Contains("RegisteredWaitHandle") || f.Contains("ThreadPoolWait") || f.Contains("MultiEndpointSession.Wait(") ||
            f.Contains("WaitForCompletion(") || f.Contains("MultiEndpointSession") && f.Contains("get_IsCompleted")) return "event-wait";
        if (f.Contains("CanLoopbackStream") || f.Contains("CanCredits") || f.Contains("CanPending")) return "caller-loop";
    }
    return frames.Any(f => f.Contains("ThreadPoolWorkQueue") || f.Contains("ThreadPoolWorker") || f.Contains("PortableThreadPool") ||
        f.Contains("TppWorkerThread")) ? "worker-dispatch" : "unattributed";
}
