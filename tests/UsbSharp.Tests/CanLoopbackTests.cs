using System.Text.Json.Nodes;
using System.Buffers.Binary;
using UsbSharp.Benchmarks;

internal static class CanLoopbackTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("libusb: 在打开设备前拒绝零个或多个匹配项", () =>
        {
            Check.Throws<IOException>(() => NativeLibUsb.SelectSingleBoard([1, 2], _ => true));
            Check.Throws<IOException>(() => NativeLibUsb.SelectSingleBoard([1, 2], _ => false));
            Check.Equal((nint)2, NativeLibUsb.SelectSingleBoard([1, 2], d => d == 2));
        }),
        ("Loopback: 同步 IN 在空读后可取消，OUT 超时不重发", WorkerTimeout),
        ("Loopback: 统计等待自己的时限到期仍报告超时", () => InitialReportTimeout()),
        ("Loopback: 等待初始统计时单槽取消保留原令牌", () => NonHeadFailure(independentCancel: true)),
        ("Loopback: 第三个槽已失败时取消并等待队首", () => NonHeadFailure(immediate: true)),
        ("Loopback: 非队首异步失败打断统计等待", () => NonHeadFailure()),
        ("Loopback: 正式窗口等待队首时非队首失败立即收尾", () => NonHeadFailure(inWindow: true)),
        ("Loopback: 队首成功时仍保留第三个槽的原始错误", () => NonHeadFailure(headSucceeds: true)),
        ("Loopback: 取消期间其他槽失败时保留两个错误并排空", () => NonHeadFailure(secondary: true)),
        ("Loopback: 单次通知在统计等待期间传递后槽取消", () => NonHeadFailure(independentCancel: true, notifyOnce: true)),
        ("Loopback: 单次通知在发送窗口打断队首等待并排空", () => NonHeadFailure(inWindow: true, secondary: true, notifyOnce: true)),
        ("Loopback: 整轮取消唤醒收发循环并等待已接纳的读请求", () => NonHeadFailure(inWindow: true, notifyOnce: true, cancelWindow: true)),
        ("Loopback: 单次通知的统计期限保留超时语义", () => InitialReportTimeout(true)),
        ("Loopback: 深度四的第三笔提交失败后等待前两笔全部排空", PartialReadSubmission),
        ("Loopback: 坏状态包与排空断连同时可追溯", CleanupFailure),
        ("Loopback: 预备阶段投递的回读仍校验，但不计入窗口延迟", () => LatencyWindowTest.RunAsync().GetAwaiter().GetResult()),
        ("Loopback: 分片普通 RX、无载荷 echo 和重复序号", MixedFrames),
        ("回归报告：五轮中位数与边界，排除预热，吞吐下降 10% 时告警", CompareThroughput),
        ("回归报告：固件、位置、电源计划或单轮负载变化时拒绝比较", RejectDifferentConfig),
        ("回归报告：丢帧、重复、板卡错误及轮数不足时失败", RejectBrokenSeries),
        ("回归报告：重读原始值、保护已有文件，拒绝缺少板卡计数的输入", RoundTripReport),
        ("长稳：比较非重叠的关闭后样本，排除初始化和单次尖峰", SoakResourceChange),
        ("长稳：恢复完成才结束本轮，丢帧时保留已完成记录", SoakReportIntegrity),
        ("长稳：取消后等待清理，报告可在运行中读取", SoakCancellation),
        ("Loopback: 实机 0x83 长度冲突时保留证据，不应用尾部额度或推进序号", InvalidStatusLength),
        ("Loopback: AUS 2.0.2 额度超限时保留报文和原额度", ExcessCredit),
        ("Loopback: 仅应用当前会话增量，支持跳号与序列回绕", CreditSequence),
    ];

    private static void WorkerTimeout()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var stop = new CancellationTokenSource();
        using var input = new CanPipeWorkers.Pipe(0x81, (_, _) =>
        {
            entered.Set();
            Check.True(release.Wait(TimeSpan.FromSeconds(5)));
            throw new UsbSharp.UsbException("read", 121);
        }, () => { });
        input.Submit(new byte[64], stop.Token);
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            Check.Throws<InvalidOperationException>(() => input.Submit(new byte[1], stop.Token));
        }
        finally { stop.Cancel(); release.Set(); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var canceled = Check.Throws<OperationCanceledException>(() => input.Result(deadline.Token));
        Check.Equal(stop.Token, canceled.CancellationToken);

        int writes = 0;
        using var output = new CanPipeWorkers.Pipe(0x01, (data, _) => ++writes == 1
            ? throw new UsbSharp.UsbException("write", 121) : data.Length, () => { });
        output.Submit(new byte[7], default);
        Check.Equal(121, Check.Throws<UsbSharp.UsbException>(() => output.Result(deadline.Token)).NativeErrorCode);
        Check.Equal(1, writes);
        output.Submit(new byte[3], default);
        Check.Equal(3, output.Result(deadline.Token));
    }

    private static void NonHeadFailure(bool immediate = false, bool headSucceeds = false, bool secondary = false, bool inWindow = false, bool independentCancel = false, bool notifyOnce = false, bool cancelWindow = false)
    {
        var reads = Enumerable.Range(0, 4).Select(_ => new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var status = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var canceled = new ManualResetEventSlim();
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var primary = new IOException("第三个槽断开");
        var other = new IOException("取消期间断开");
        byte[] sync = new byte[18];
        BinaryPrimitives.WriteUInt32LittleEndian(sync, 123);
        sync[8] = sync[10] = sync[16] = 1;
        int count = 0;
        int reports = 0, writes = 0;
        using var readStop = new CancellationTokenSource();
        var timeline = cancelWindow ? new StopTimeline() : null;
        if (immediate) reads[2].SetException(primary);
        var run = CanLoopbackStream.MeasureAsync(Submit, "test", false, CanCredits.FromReply(sync, 123), cancelWindow ? 30 : 1, 14,
            new("fake", 80_000_000, new string('0', 44)), watchdog.Token, timeline: timeline, readDepth: 4, notifyOnce: notifyOnce, wakeScanOnCancellation: cancelWindow);
        try
        {
            if (inWindow) Check.Equal(1, writes);
            if (headSucceeds) reads[0].SetResult(0);
            if (cancelWindow) watchdog.Cancel();
            else if (independentCancel)
            {
                readStop.Cancel();
                reads[2].SetCanceled(readStop.Token);
            }
            else if (!immediate) reads[2].SetException(primary);
            Check.True(canceled.Wait(TimeSpan.FromSeconds(2)), "队首或统计仍挂起时没有发起取消。");
            if (timeline is not null) Check.True(SpinWait.SpinUntil(() => Volatile.Read(ref timeline.CancelStarted) != 0, TimeSpan.FromSeconds(2)));
            if (secondary) reads[1].SetException(other);
            Check.True(!run.IsCompleted, "未等待其余读取收尾。");
        }
        finally
        {
            foreach (var read in reads) read.TrySetResult(0);
            status.TrySetResult(0);
        }
        if (secondary)
        {
            var error = Check.Throws<AggregateException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Check.True(ReferenceEquals(primary, error.InnerExceptions[0]) && ReferenceEquals(other, error.InnerExceptions[1].InnerException));
        }
        else if (cancelWindow)
        {
            var error = Check.Throws<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Check.Equal(watchdog.Token, error.CancellationToken);
        }
        else if (independentCancel)
        {
            var error = Check.Throws<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Check.Equal(readStop.Token, error.CancellationToken);
            Check.True(!watchdog.IsCancellationRequested);
        }
        else Check.True(ReferenceEquals(primary, Check.Throws<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult())));

        Task<int> Submit(byte pipe, Memory<byte> buffer, CancellationToken token)
        {
            if (pipe == 0x83)
            {
                if (!inWindow || ++reports != 1) return status.Task;
                var report = buffer.Span[..48];
                report.Clear();
                BinaryPrimitives.WriteUInt16LittleEndian(report, 0x4344);
                report[2] = 2; report[3] = 1; report[4] = 48;
                BinaryPrimitives.WriteUInt32LittleEndian(report[6..], 123);
                report[10] = 1; report[14] = 2; report[16] = 30;
                return Task.FromResult(48);
            }
            if (pipe == 0x01) { writes++; return Task.FromResult(buffer.Length); }
            Check.Equal((byte)0x81, pipe);
            if (count == 0) token.Register(canceled.Set);
            return reads[count++].Task;
        }
    }

    private static void InitialReportTimeout(bool notifyOnce = false)
    {
        byte[] sync = new byte[18];
        BinaryPrimitives.WriteUInt32LittleEndian(sync, 123);
        sync[8] = sync[10] = sync[16] = 1;
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = CanLoopbackStream.MeasureAsync(Wait, "test", false, CanCredits.FromReply(sync, 123), 1, 14,
            new("fake", 80_000_000, new string('0', 44)), watchdog.Token, readDepth: 4, notifyOnce: notifyOnce);
        var timeout = Check.Throws<TimeoutException>(() => run.GetAwaiter().GetResult());
        Check.Equal("等待周期统计超时。", timeout.Message);
        Check.True(!watchdog.IsCancellationRequested);

        static async Task<int> Wait(byte pipe, Memory<byte> buffer, CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return 0;
        }
    }

    private static void PartialReadSubmission()
    {
        byte[] sync = new byte[18];
        BinaryPrimitives.WriteUInt32LittleEndian(sync, 123);
        sync[8] = sync[10] = sync[16] = 1;
        var credit = CanCredits.FromReply(sync, 123);
        var first = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new IOException("第三次提交失败");
        int calls = 0;
        CancellationToken transferToken = default;
        Memory<byte> firstBuffer = default;
        Task run = CanLoopbackStream.MeasureAsync(Submit, "test", false, credit, 1, 14,
            new("fake", 80_000_000, new string('0', 44)), default, readDepth: 4);
        try
        {
            Check.Equal(3, calls);
            Check.True(transferToken.IsCancellationRequested && !run.IsCompleted);
            first.SetResult(0);
            Check.True(!run.IsCompleted);
        }
        finally { first.TrySetResult(0); second.SetResult(0); }
        var error = Check.Throws<IOException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Check.True(ReferenceEquals(failure, error));

        Task<int> Submit(byte pipe, Memory<byte> buffer, CancellationToken token)
        {
            Check.Equal((byte)0x81, pipe);
            switch (++calls)
            {
                case 1: transferToken = token; firstBuffer = buffer; return first.Task;
                case 2: Check.True(!buffer.Equals(firstBuffer)); return second.Task;
                default: throw failure;
            }
        }
    }

    private static void CleanupFailure()
    {
        const string malformed = "444302000E007B000000010000000100040001000000";
        byte[] sync = new byte[18];
        BinaryPrimitives.WriteUInt32LittleEndian(sync, 123);
        sync[8] = sync[10] = sync[16] = 1;
        var credit = CanCredits.FromReply(sync, 123);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var failure = Check.Throws<AggregateException>(() => CanLoopbackStream.MeasureAsync(Bulk, "test", false, credit, 1, 1,
            new("fake", 80_000_000, new string('0', 44)), deadline.Token).GetAwaiter().GetResult());
        Check.Equal(2, failure.InnerExceptions.Count);
        Check.True(failure.InnerExceptions[0] is InvalidDataException && failure.InnerExceptions[0].Message.Contains(malformed));
        Check.True(failure.InnerExceptions[1].InnerException is UsbSharp.UsbException { NativeErrorCode: 1167, PipeId: 0x81 });

        async Task<int> Bulk(byte pipe, Memory<byte> buffer, CancellationToken token)
        {
            if (pipe == 0x83) { var bad = Convert.FromHexString(malformed); bad.CopyTo(buffer); return bad.Length; }
            Check.Equal((byte)0x81, pipe);
            try { await Task.Delay(Timeout.Infinite, token); }
            catch (OperationCanceledException) { throw new UsbSharp.UsbException("WinUsb_GetOverlappedResult", 1167, pipe); }
            return 0;
        }
    }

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
        Reject(baseline with { Schema = 2 });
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

    private static void SoakResourceChange()
    {
        SoakSample[] samples = [.. new[] { 1000, 6, 4, 5, 42, 11, 10, 300 }.Select(n => new SoakSample(n, n * 10, n * 100))];
        Check.Equal(null, SoakSample.MedianChange(samples[..6]));
        Check.Equal(new SoakSample(6, 60, 600), SoakSample.MedianChange(samples));
    }

    private static JsonNode[] ReadSoak(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line)!).ToArray();
    }

    private static void SoakReportIntegrity()
    {
        var run = Series().Runs[0];
        string path = Path.Combine(Path.GetTempPath(), $"usbsharp-{Guid.NewGuid():N}.jsonl");
        int opens = 0;
        try
        {
            Task<CanRun> Fake(CancellationToken token) => Task.FromResult(++opens == 1 ? run : run with { Duplicates = 1 });
            Check.Throws<InvalidDataException>(() => CanSoak.RunAsync(path, 3, 10, default, Fake).GetAwaiter().GetResult());
            var events = ReadSoak(path);
            Check.Equal("Started,CycleStarted,Closed,CycleStarted,Failed", string.Join(',', events.Select(e => (string?)e["Kind"])));
            Check.Equal(1, (int)events[^1]["Data"]!["CompletedCycles"]!);
            Check.Equal(2000, (int)events[^1]["Data"]!["VerifiedFrames"]!);
            Check.Throws<IOException>(() => CanSoak.RunAsync(path, 1, 10, default, Fake).GetAwaiter().GetResult());
            Check.Equal(2, opens);
            Check.Equal(events.Length, ReadSoak(path).Length);
        }
        finally { File.Delete(path); }
    }

    private static void SoakCancellation()
    {
        string path = Path.Combine(Path.GetTempPath(), $"usbsharp-{Guid.NewGuid():N}.jsonl");
        using var stop = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CanRun> Fake(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await release.Task; }
            throw new InvalidOperationException();
        }
        try
        {
            var work = CanSoak.RunAsync(path, 2, 10, stop.Token, Fake);
            stop.Cancel();
            Check.True(!work.IsCompleted);
            Check.Equal("CycleStarted", (string?)ReadSoak(path)[^1]["Kind"]);
            release.SetResult();
            Check.Throws<OperationCanceledException>(() => work.GetAwaiter().GetResult());
            var end = ReadSoak(path)[^1];
            Check.Equal("Cancelled", (string?)end["Kind"]);
            Check.Equal(0, (int)end["Data"]!["CompletedCycles"]!);
        }
        finally { release.TrySetResult(); File.Delete(path); }
    }

    private static void MixedFrames()
    {
        const uint cookie = 0xDEADBEEF;
        var receiver = new CanLoopbackStream.Receiver(cookie, 4);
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

    private static void InvalidStatusLength()
    {
        // UsbSharp 与独立 C/libusb 在同一板卡上分别捕获的 22 B。
        CheckCaptured("444302000E001BD64B431FD2AF190100040001000000", "1BD64B431FD2AF1901006000000000006000", 1);
        CheckCaptured("444302000E002BAEB315E471F5470100040004000000", "2BAEB315E371F54701006000000000006000", 4);

        static void CheckCaptured(string captured, string syncHex, int delta)
        {
            byte[] packet = Convert.FromHexString(captured);
            byte[] sync = Convert.FromHexString(syncHex);
            var credits = CanCredits.FromReply(sync, BinaryPrimitives.ReadUInt32LittleEndian(sync));
            credits.Reserve(delta);
            var error = Check.Throws<InvalidDataException>(() => credits.Accept(packet));
            Check.True(error.Message.Contains(captured));
            Check.Equal(96 - delta, credits.Available);

            // 用同一序号构造合法对照包。若坏包已推进序号，此处就收不到额度。
            packet[3] = 1;
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)packet.Length);
            credits.Accept(packet);
            credits.Accept(packet);
            Check.Equal(96, credits.Available);
            Check.Throws<InvalidDataException>(() => credits.Accept([0x44]));
        }
    }

    private static void ExcessCredit()
    {
        const string captured = "444302011600AA67AD1C2B4892010100040008000000";
        byte[] packet = Convert.FromHexString(captured);
        // 构造与故障时相同的会话、下一序号及 89/96 可用额度。
        var sync = Convert.FromHexString("AA67AD1C0C48920101006000000000006000");
        var credits = CanCredits.FromReply(sync, 0x1CAD67AA);
        credits.Reserve(7);
        var error = Check.Throws<InvalidDataException>(() => credits.Accept(packet));
        Check.True(error.Message.Contains(captured));
        Check.True(error.Message.Contains("可用 89，回补 8，容量 96"));
        Check.Equal(89, credits.Available);

        // 同一序号、回补 7 的合法对照包应当只应用一次。
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(18), 7);
        credits.Accept(packet);
        credits.Accept(packet);
        Check.Equal(96, credits.Available);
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
