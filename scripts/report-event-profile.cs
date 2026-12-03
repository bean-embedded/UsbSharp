#:property PublishAot=false
#:package Microsoft.Diagnostics.Tracing.TraceEvent@4.0.2
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using System.Text.Json;

bool types = args is [_, "--types"];
bool detailed = types || args is [_, "--detail"];
if ((args.Length != 1 && !detailed) || !File.Exists(args[0]))
{
    Console.Error.WriteLine("用法：dotnet run --file scripts/report-event-profile.cs -- <单次回环.nettrace> [--detail|--types]");
    return 2;
}

string scratch = Path.Combine(Path.GetTempPath(), $"usbsharp-{Guid.NewGuid():N}.etlx");
try
{
    TraceLog.CreateFromEventPipeDataFile(Path.GetFullPath(args[0]), scratch);
    using var trace = new TraceLog(scratch);
    bool started = false, finished = false;
    int pid = -1;
    var groups = new Dictionary<string, (long Bytes, int Ticks)>();
    foreach (var entry in trace.Events)
    {
        if (entry.ProviderName == "UsbSharp-Benchmark")
        {
            if ((int)entry.ID == 1)
            {
                if (started) throw new InvalidDataException("一个文件只接受一个测量窗口。");
                started = true;
                pid = entry.ProcessID;
            }
            if ((int)entry.ID == 2)
            {
                if (!started || finished || entry.ProcessID != pid) throw new InvalidDataException("测量结束标记不匹配。");
                finished = true;
            }
            continue;
        }
        if (!started || finished || entry.ProcessID != pid || entry is not GCAllocationTickTraceData tick) continue;
        var frame = entry.CallStack();
        string group = frame is null ? "NoStack" : "Other";
        for (; frame is not null; frame = frame.Caller)
        {
            string name = frame.CodeAddress.FullMethodName;
            if (detailed)
            {
                string? category = AllocationGroup(name, tick.TypeName);
                if (category is null) continue;
                group = category;
                break;
            }
            // 从分配点往外走，按最近的项目组件计一次，避免嵌套调用重复归因。
            if (name.StartsWith("UsbSharp.Transfers.OverlappedRequest", StringComparison.Ordinal)) { group = "OverlappedRequest"; break; }
            if (name.StartsWith("UsbSharp.Transfers.EventCompletionCoordinator.Register(", StringComparison.Ordinal) ||
                name.StartsWith("UsbSharp.Transfers.EventCompletionCoordinator+SignalWait..ctor(", StringComparison.Ordinal))
            {
                group = "WaitRegistration";
                break;
            }
            if (name.StartsWith("UsbSharp.Transfers.EventCompletionCoordinator", StringComparison.Ordinal)) { group = "EventCompletionCoordinator"; break; }
            if (name.StartsWith("UsbSharp.UsbDevice", StringComparison.Ordinal)) { group = "UsbDevice"; break; }
            if (name.StartsWith("UsbSharp.Benchmarks.", StringComparison.Ordinal)) { group = "Benchmark"; break; }
        }
        if (types)
        {
            if (tick.TypeName == "PipeSubmission") group = "RequestState";
            group += " | " + tick.TypeName;
        }
        var previous = groups.GetValueOrDefault(group);
        groups[group] = (previous.Bytes + tick.AllocationAmount64, previous.Ticks + 1);
    }
    if (!finished || trace.EventsLost != 0 || groups.Count == 0)
        throw new InvalidDataException($"采样不完整：窗口开始={started}，结束={finished}，丢失事件 {trace.EventsLost}，分配组数 {groups.Count}。");
    long total = groups.Values.Sum(g => g.Bytes);
    Console.WriteLine(JsonSerializer.Serialize(new { SampledBytes = total, Groups = groups.OrderByDescending(p => p.Value.Bytes)
        .Select(p => new { Group = p.Key, p.Value.Bytes, p.Value.Ticks, Percent = Math.Round(100.0 * p.Value.Bytes / total, 1) }) }));
    return 0;
}
finally { File.Delete(scratch); }

// 先找距离分配点最近的库或基准帧，再用类型分辨被 JIT 内联到同一帧的对象。
static string? AllocationGroup(string frame, string type)
{
    if (frame.StartsWith("UsbSharp.Transfers.EventCompletionCoordinator", StringComparison.Ordinal))
    {
        if (type.Contains("<RunAsync>") && type.StartsWith("AsyncStateMachineBox")) return "CoordinatorStateMachine";
        if (type.Contains("CancellationPromise")) return "CancellationWait";
        if (type == "System.Threading.RegisteredWaitHandle" || type.Contains("WaitOrTimerCallback") ||
            frame.StartsWith("UsbSharp.Transfers.EventCompletionCoordinator.Register(")) return "WaitRegistration";
        if (type == "SignalWait" || type is "System.Threading.Tasks.Task`1[System.Boolean]" or
            "System.Threading.Tasks.TaskCompletionSource`1[System.Boolean]") return "SignalTask";
        if (type == "UsbSharp.Transfers.OverlappedRequest") return "RequestStorage";
        return "OtherCoordinator";
    }
    if (frame.StartsWith("UsbSharp.Transfers.OverlappedRequest")) return "RequestStorage";
    if (frame.StartsWith("UsbSharp.UsbDevice"))
    {
        if (type.Contains("<CompleteRequestAsync>")) return "DeviceCompletionStateMachine";
        // PipeSubmission 取代旧版提交闭包，仍归入同一组以便比较。
        if (type.Contains("DisplayClass") || type is "SubmitNative" or "QueryNative" or "CancelNative" or "PipeSubmission" ||
            type.EndsWith("+PipeSubmission", StringComparison.Ordinal)) return "DeviceTransferDelegates";
        return "OtherDevice";
    }
    if (frame.StartsWith("LibUsbDotNet.")) return "LibUsbDotNet";
    if (frame.StartsWith("Program+") && frame.Contains("Transfer|")) return "ComparisonAdapter";
    if (frame.StartsWith("UsbSharp.Benchmarks.")) return "Benchmark";
    return null;
}
