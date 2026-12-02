using System.Buffers.Binary;
using UsbSharp.Benchmarks;

internal static class CanLoopbackTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Loopback: 分片普通 RX、无载荷 echo 和重复序号", MixedFrames),
        ("回归报告：五轮中位数与边界，排除预热，吞吐下降 10% 时告警", CompareThroughput),
        ("回归报告：固件、位置、电源计划或单轮负载变化时拒绝比较", RejectDifferentConfig),
        ("回归报告：丢帧、重复、板卡错误及轮数不足时失败", RejectBrokenSeries),
        ("回归报告：重读原始值、保护已有文件，拒绝缺少板卡计数的输入", RoundTripReport),
        ("Loopback: 仅应用当前会话增量，支持跳号与序列回绕", CreditSequence),
    ];

    private static CanSeries Series()
    {
        var load = new CanWorkload("test", 80_000_000, new string('0', 44));
        var run = new CanRun("UsbSharp", false, 10, 14, load, 4096, 1, 7, new(2000, 2000, 0, 0, 2000, 0),
            2000, 2000, 0, 0, 0, 1000, 10, 80000, 72000, 64, .5, .4, .7, .8, 600, 123400, .5);
        var host = new CanHost("X64", ".NET 11", "Windows", "CPU", "Release", "USB(2)", Guid.NewGuid());
        return new(1, DateTimeOffset.UtcNow, "test-a", host, run with { WindowFrames = 100 },
            [.. new[] { 1010, 980, 1000, 990, 1020 }.Select(n => run with { WindowFrames = n })]);
    }

    private static void CompareThroughput()
    {
        var baseline = Series();
        Check.Equal(new RangeSummary(100, 98, 102), baseline.Summary["FramesPerSecond"]);
        Check.Equal((0d, false), CanSeries.Compare(baseline, baseline with { LibraryVersion = "test-b" }));
        CanSeries At(int frames) => baseline with { Runs = [.. baseline.Runs.Select(r => r with { WindowFrames = frames })] };
        Check.True(!CanSeries.Compare(baseline, At(901)).Warn);
        Check.Equal((-10d, true), CanSeries.Compare(baseline, At(900)));
        Check.Equal((-20d, true), CanSeries.Compare(baseline, At(800)));
    }

    private static void RejectDifferentConfig()
    {
        var baseline = Series();
        void Reject(CanSeries other) => Check.Throws<InvalidDataException>(() => CanSeries.Compare(baseline, other));
        Reject(baseline with { Host = baseline.Host with { UsbLocation = "USB(3)" } });
        Reject(baseline with { Host = baseline.Host with { PowerScheme = Guid.NewGuid() } });
        var load = baseline.Warmup.Workload with { Firmware = "test2" };
        Reject(baseline with { Warmup = baseline.Warmup with { Workload = load },
            Runs = [.. baseline.Runs.Select(r => r with { Workload = load })] });
        Reject(baseline with { Runs = [baseline.Runs[0] with { RawIo = true }, .. baseline.Runs[1..]] });
    }

    private static void RejectBrokenSeries()
    {
        var baseline = Series();
        var run = baseline.Runs[0];
        void Reject(CanSeries series) => Check.Throws<InvalidDataException>(() => CanSeries.Compare(baseline, series));
        foreach (var bad in new[] { run with { RxVerified = 1999 }, run with { Duplicates = 1 }, run with { TailBytes = 2 },
            run with { Board = run.Board with { RxDropped = 1 } }, run with { Board = run.Board with { Failed = 1 } },
            run with { Board = run.Board with { Completed = 1999 } }, run with { RxLatencySamples = 0 } })
            Reject(baseline with { Runs = [bad, .. baseline.Runs[1..]] });
        Reject(baseline with { Runs = baseline.Runs[..4] });
        Reject(baseline with { Warmup = run with { Duplicates = 1 } });
    }

    private static void RoundTripReport()
    {
        var series = Series();
        string path = Path.Combine(Path.GetTempPath(), $"usbsharp-{Guid.NewGuid():N}.json");
        try
        {
            series.Save(path);
            Check.Throws<IOException>(() => series.Save(path));
            var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            data["Summary"]!["FramesPerSecond"]!["Median"] = 1;
            File.WriteAllText(path, data.ToJsonString());
            Check.Equal((0d, false), CanSeries.Compare(series, CanSeries.Read(path)));
            data["Runs"]![1]!["Board"]!.AsObject().Remove("RxDropped");
            File.WriteAllText(path, data.ToJsonString());
            Check.Throws<System.Text.Json.JsonException>(() => CanSeries.Read(path));
        }
        finally { File.Delete(path); }
    }

    private static void MixedFrames()
    {
        const uint cookie = 0xDEADBEEF;
        var receiver = new CanLoopbackStream.Receiver(cookie);
        byte[] tx = new byte[72];
        CanLoopbackStream.Encode(tx, cookie, 3);
        Check.Equal("23010000F3000000EFBEADDE03000000", Convert.ToHexString(tx.AsSpan(0, 16)));
        byte[] rx = new byte[80], echo = new byte[16];
        tx.AsSpan(0, 4).CopyTo(rx);
        rx[13] = 0xF5; rx[14] = rx[15] = 0xFF;
        tx.AsSpan(8).CopyTo(rx.AsSpan(16));
        echo[13] = 0xFF;
        byte[] stream = [..echo, ..rx, ..rx];
        foreach (byte b in stream) receiver.Accept([b], 4);
        Check.Equal(1, receiver.Frames);
        Check.Equal(1, receiver.Duplicates);
        Check.Equal(1, receiver.Echoes);
        Check.Equal(0, receiver.TailLength);
        Check.Equal(176L, receiver.WireBytes);
        rx[^1]++;
        Check.Throws<InvalidDataException>(() => receiver.Accept(rx, 4));
    }

    private static void CreditSequence()
    {
        byte[] sync = Convert.FromHexString("34120000FEFFFFFF01006000000000006000");
        var c = CanCredits.FromReply(sync, 0x1234);
        c.Reserve(50);
        byte[] status = Convert.FromHexString("44430201160034120000FEFFFFFF0100040007000000");
        c.Accept(status);
        c.Accept(status);
        Check.Equal(53, c.Available);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(10), 1);
        status[6]++;
        c.Accept(status);
        Check.Equal(53, c.Available);
        status[6]--;
        status[3] = 2;
        Check.Throws<InvalidDataException>(() => c.Accept(status));
        status[3] = 1;
        c.Accept(status);
        Check.Equal(60, c.Available);
    }
}
