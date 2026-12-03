using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

// 各段按主机观察到的完成点计时，单位为毫秒。
internal sealed record CanStopTiming(double TailFrames, double FinalBoardReport, double NotifyCancellation,
    double? AbortPipes, double CollectResults, double PostDrainCleanup, double DeviceClose, double Total);

internal sealed record CanRun(string Backend, bool RawIo, int Seconds, int Window, CanWorkload Workload,
    int RxBlockBytes, int RxDepth, int MaxTxBatchFrames, CanCredits.Stats Board, int TxConfirmed, int RxVerified,
    int Duplicates, int Echoes, int TailBytes, int WindowFrames, double ElapsedSeconds, long UsbInBytes, long UsbOutBytes,
    int RxLatencySamples, double? RxMeanMilliseconds, double? RxP50Milliseconds, double? RxP95Milliseconds,
    double? RxP99Milliseconds, double ProcessCpuMilliseconds, long ProcessAllocatedBytes, double DrainMilliseconds)
{
    public int WindowTransfers { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CanStopTiming? StopTimingMilliseconds { get; init; }
    public int Missing => TxConfirmed - RxVerified;
    public double FramesPerSecond => WindowFrames / ElapsedSeconds;
    public double UsbInMiBps => UsbInBytes / (ElapsedSeconds * 1048576);
    public double UsbOutMiBps => UsbOutBytes / (ElapsedSeconds * 1048576);
    public double CanPayloadMiBps => FramesPerSecond * 64 / 1048576;

    internal void CheckIntegrity()
    {
        if (RxVerified <= 0 || Missing != 0 || Duplicates != 0 || TailBytes != 0)
            throw new InvalidDataException($"回环帧不完整：TX={TxConfirmed}，RX={RxVerified}，重复={Duplicates}，残留字节={TailBytes}。");
        if (Board.TxDropped != 0 || Board.Failed != 0 || Board.RxDropped != 0 ||
            Board.Admitted != TxConfirmed || Board.Completed != TxConfirmed || Board.Received != RxVerified)
            throw new InvalidDataException($"板卡统计与回环不符：{Board}，主机 TX={TxConfirmed}，RX={RxVerified}。");
    }

    internal void CheckMeasurement()
    {
        CheckIntegrity();
        if (string.IsNullOrWhiteSpace(Backend) || string.IsNullOrWhiteSpace(Workload.Firmware) || Workload.CanClockHz == 0 ||
            Workload.ChannelTiming.Length != 44 || !Workload.ChannelTiming.All(Uri.IsHexDigit) || Seconds is < 1 or > 300 ||
            Window is < 1 or > 96 || RxBlockBytes <= 0 || RxDepth <= 0 || MaxTxBatchFrames <= 0)
            throw new InvalidDataException("回环配置无效。");
        if (WindowFrames <= 0 || WindowFrames > RxVerified || ElapsedSeconds < Seconds || UsbInBytes <= 0 || UsbOutBytes <= 0 ||
            ProcessCpuMilliseconds < 0 || ProcessAllocatedBytes < 0 || DrainMilliseconds < 0)
            throw new InvalidDataException("测量窗口或资源计数无效。");
        if (RxLatencySamples is < 1 or > 4096 || RxMeanMilliseconds is null or < 0 || RxP50Milliseconds is null or < 0 ||
            RxP95Milliseconds is null || RxP99Milliseconds is null || RxP95Milliseconds < RxP50Milliseconds ||
            RxP99Milliseconds < RxP95Milliseconds)
            throw new InvalidDataException("延迟样本或分位数无效。");
    }

    internal bool SameLoad(CanRun other) => (Backend, RawIo, Seconds, Window, Workload, RxBlockBytes, RxDepth, MaxTxBatchFrames) ==
        (other.Backend, other.RawIo, other.Seconds, other.Window, other.Workload, other.RxBlockBytes, other.RxDepth, other.MaxTxBatchFrames);
}

internal sealed record CanHost(string Architecture, string Framework, string OS, string Cpu, string Build,
    string UsbLocation, Guid PowerScheme)
{
    internal static CanHost Current(string location, Guid power) => new(RuntimeInformation.ProcessArchitecture.ToString(),
        RuntimeInformation.FrameworkDescription, RuntimeInformation.OSDescription,
        Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? throw new IOException("无法读取处理器标识。"),
        typeof(CanHost).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration, location, power);
}

internal sealed record RangeSummary(double Median, double Min, double Max);

internal sealed record CanSeries(int Schema, DateTimeOffset CapturedUtc, string LibraryVersion, CanHost Host,
    CanRun Warmup, CanRun[] Runs)
{
    internal const int Measurements = 5;
    internal const double WarningPercent = 10;
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    // 报告里保留每轮原始值。离线读取后重新求中位数，因此编辑旧的 Summary 不会改变比较结果。
    public Dictionary<string, RangeSummary> Summary => new()
    {
        ["FramesPerSecond"] = Range(r => r.FramesPerSecond), ["UsbInMiBps"] = Range(r => r.UsbInMiBps),
        ["UsbOutMiBps"] = Range(r => r.UsbOutMiBps), ["RxMeanMilliseconds"] = Range(r => r.RxMeanMilliseconds!.Value),
        ["RxP50Milliseconds"] = Range(r => r.RxP50Milliseconds!.Value), ["RxP95Milliseconds"] = Range(r => r.RxP95Milliseconds!.Value),
        ["RxP99Milliseconds"] = Range(r => r.RxP99Milliseconds!.Value), ["ProcessCpuMilliseconds"] = Range(r => r.ProcessCpuMilliseconds),
        ["ProcessAllocatedBytes"] = Range(r => r.ProcessAllocatedBytes), ["DrainMilliseconds"] = Range(r => r.DrainMilliseconds)
    };

    private RangeSummary Range(Func<CanRun, double> metric)
    {
        var sorted = Runs.Select(metric).Order().ToArray();
        return new(sorted[Measurements / 2], sorted[0], sorted[^1]);
    }

    internal void Validate()
    {
        if (Schema is not (1 or 2) || CapturedUtc == default || string.IsNullOrWhiteSpace(LibraryVersion) || Host.PowerScheme == Guid.Empty ||
            new[] { Host.UsbLocation, Host.Cpu, Host.Architecture, Host.Framework, Host.OS, Host.Build }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidDataException("报告版本或测试环境信息无效。");
        if (Runs.Length != Measurements) throw new InvalidDataException($"需要 {Measurements} 轮正式测量，实际 {Runs.Length} 轮。");
        Warmup.CheckMeasurement();
        for (int i = 0; i < Runs.Length; i++)
        {
            var run = Runs[i] ?? throw new InvalidDataException($"缺少第 {i + 1} 轮结果。");
            try { run.CheckMeasurement(); }
            catch (InvalidDataException e) { throw new InvalidDataException($"第 {i + 1} 轮：{e.Message}", e); }
            if (!Warmup.SameLoad(run)) throw new InvalidDataException($"第 {i + 1} 轮的负载配置与预热不同。");
        }
    }

    internal static CanSeries Read(string path)
    {
        using var file = File.OpenRead(path);
        var report = JsonSerializer.Deserialize<CanSeries>(file, Json) ?? throw new InvalidDataException("报告为空。");
        report.Validate();
        return report;
    }

    internal void Save(string path)
    {
        Validate();
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = File.Open(temp, FileMode.CreateNew)) JsonSerializer.Serialize(file, this, Json);
            File.Move(temp, path); // 同目录发布完整报告，保留已有基线。
        }
        finally { File.Delete(temp); }
    }

    internal static (double ChangePercent, bool Warn) Compare(CanSeries baseline, CanSeries current)
    {
        baseline.Validate();
        current.Validate();
        if (baseline.Schema != current.Schema) throw new InvalidDataException("延迟采样口径不同，请重新采集基线。");
        if (baseline.Host != current.Host) throw new InvalidDataException($"测试环境不同。基线 {baseline.Host}；本次 {current.Host}。");
        if (!baseline.Warmup.SameLoad(current.Warmup)) throw new InvalidDataException("固件或负载配置不同，请核对两份报告的 Warmup 字段。");
        double oldFps = baseline.Range(r => r.FramesPerSecond).Median;
        double newFps = current.Range(r => r.FramesPerSecond).Median;
        return ((newFps - oldFps) / oldFps * 100, newFps <= oldFps * (1 - WarningPercent / 100));
    }
}
