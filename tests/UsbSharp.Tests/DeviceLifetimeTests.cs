using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Discovery;
using UsbSharp.Transfers;

internal static unsafe class DeviceLifetimeTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Recovery: Pin 期间已恢复管道，旧投递被拒绝", RecoverDuringPin),
        ("Policies: Pin 期间启用 RAW_IO，投递前按最新约束校验", RawIoDuringPin),
        ("Settings: 切换中断保留 Win32 995 和接口变更分类", SwitchError),
        ("Settings: Pin 期间切换并切回也不会投递旧快照", () => SwitchDuringPin(false)),
        ("Settings: 缓存命中后 Pin 期间切换再切回仍拒绝旧端点", () => SwitchDuringPin(true)),
        ("Settings: 单设置接口在原生确认成功后才复用", CacheAfterConfirmation),
        ("Settings: 多设置或未枚举接口逐笔查询", QueryWithoutSingleSetting),
        ("Concurrency: IN/OUT 并发准备并逆序完成，各自保留结果", ConcurrentPipes),
        ("Concurrency: 同一管道的超时设置可在两次请求投递之间执行", PolicyBetweenSubmissions),
        ("Concurrency: 配置 OUT 超时期间 IN 请求可报告失败", CompletionDuringPolicy),
        ("Concurrency: 设备取消尚未返回时请求可完成且文件仍打开", CompletionDuringClose),
        ("System: 同步 IN 等待期间异步 OUT 命令可提交并收到应答", () => SystemSyncRead(false)),
        ("System: 关闭取消在途同步 IN 并等待其收尾", () => SystemSyncRead(true)),
        ("System: 同步 OUT 调用等待期间已投递的真实读取可返回", SystemCompletionDuringWrite),
        ("Timeout: 定向取消与驱动超时竞争时保留传输错误 121", () => CancelOutcome(0, 121)),
        ("System: 命名管道等待超时后原请求继续使用缓冲区并收到数据", SystemWaitTimeout),
        ("Cancel: 公开读写接受已取消令牌且不固定缓冲区", PreCanceled),
        ("Cancel: 在 Pin 内取消后不投递", CancelDuringPin),
        ("Cancel: 在投递中取消后仅定向取消一次并等待 995", CancelDuringSubmit),
        ("Cancel: 定向取消与短写竞争时返回实际成功长度", () => CancelOutcome(0, 0, isRead: false)),
        ("Cancel: 未找到请求时保留成功结果", () => CancelOutcome(1168, 0)),
        ("Cancel: 未找到请求时保留外部中止错误", () => CancelOutcome(1168, 995)),
        ("Cancel: 定向取消失败后等待收尾并报告取消错误", () => CancelOutcome(5, 0)),
        ("Cancel: 最终传输失败优先于取消入口失败", () => CancelOutcome(5, 31)),
        ("Cancel: 定向取消与设备关闭并发时保留句柄直到收尾", CloseDuringTargetedCancel),
        ("Cancel: 取消已完成请求不再访问原生指针", LateCancellation),
        ("System: 真实立即读取的事件复用后，过期通知不能结束新读取", () => SystemPoolReuse(false)),
        ("System: 集中等待复用事件后，迟到信号仍需查询原生终态", () => SystemPoolReuse(true)),
        ("System: 池化读取定向取消后，关闭会话排空其余真实 I/O", SystemPoolCancelAndClose),
        ("System: 同一命名管道的两次真实读取仅取消指定请求", SystemTargetedCancel),
        ("System: 四笔同端点读取定向取消一笔，其余三笔按提交顺序收到短读", () => SystemFourReadCancel(false)),
        ("System: 集中等待时第三笔单独取消，队首挂起，其余读取按序排空", () => SystemFourReadCancel(true)),
        ("System: 关闭会话等待四笔真实读取到达终态并解除固定", () => SystemFourReadClose(false)),
        ("System: 集中等待的关闭操作等待查询和解除固定", () => SystemFourReadClose(true)),
        ("IOCP: 同步返回的读取也收割完成包，保留短读长度", PortInlineRead),
        ("IOCP: 系统工作线程上阻塞的用户续体不能阻止另一笔公开请求完成", PortBlockedConsumer),
        ("IOCP: 定向取消第三次读取，其他读取正常交付", () => SystemFourReadCancel(false, port: true)),
        ("IOCP: 关闭等待真实取消完成和解除固定", () => SystemFourReadClose(false, port: true)),
        ("IOCP: 错误包查询抛异常后重查并保留原生失败", PortQueryFailure),
        ("IOCP: 数组提交失败后退还在途计数，下一笔切片短读仍能完成", PortArraySubmitFailure),
        ("IOCP: 自定义 Pin 切换设置后拒绝旧端点并解除固定", PortReentrantPin),
        ("IOCP: 已入队的取消回调在同槽重用后只认原 Task", PortLateCancelAfterReuse),
        ("IOCP: 数组读取定向取消后，同批其他读取可继续完成或关闭排空", PortArrayCancelAndClose),
        ("AsyncPipes: 公开读写拒绝无效端点和已关闭会话", PublicValidation),
        ("AsyncPipes: 挂起读取写入指定切片并返回短读长度", ReadSlice),
        ("AsyncPipes: 写入只读切片并报告短写，不补发", WriteSlice),
        ("AsyncPipes: Pin 内关闭会话时不再投递已准备请求", CloseDuringPin),
        ("Lifetime: 在立即及挂起完成的 Unpin 中拒绝同步关闭并允许发起异步关闭", UnpinClose),
        ("Lifetime: 空闲异步关闭不调用取消", Idle),
        ("Lifetime: 取消返回后保留内存和两个句柄直到请求收尾", ShutdownOrder),
        ("Lifetime: 同步 Dispose 等待原生请求结束", SynchronousClose),
        ("Lifetime: 关闭期间拒绝新请求和同步操作", StopAdmission),
        ("Lifetime: 多个请求逆序完成后才释放设备", MultipleRequests),
        ("Lifetime: 并发同步和异步关闭共用一次取消和释放", ConcurrentClose),
        ("Lifetime: 已完成请求不触发取消", AlreadyCompleted),
        ("Lifetime: 取消未找到仍等到请求收尾", CancelNotFound),
        ("Lifetime: 取消失败先排空并释放再报告错误", CancelFailure),
        ("Lifetime: 取消入口抛异常也先排空", CancelException),
        ("Lifetime: 取消后仍可能正常完成", SuccessfulCompletionAfterCancel),
        ("Lifetime: 投递与关闭竞争不会先取消后投递", CloseDuringSubmit),
        ("Lifetime: 查询未返回时关闭不释放句柄", CloseDuringQuery),
        ("Lifetime: 立即完成不遗留在途计数", Immediate),
        ("Lifetime: 投递失败不遗留在途计数", SubmitFailure),
        ("Lifetime: 投递入口抛异常不遗留在途计数", SubmitException),
        ("Lifetime: 排空后释放异常仍关闭文件并共享错误", FreeException),
        ("Lifetime: 初次等待注册失败不遗留在途计数", RegistrationFailure),
        ("Lifetime: 固定内存失败不遗留在途计数", PinFailure),
        ("Lifetime: 非本会话端点在固定内存前被拒绝", ForeignEndpoint),
        ("Lifetime: 空读取不创建原生请求", EmptyRead),
        ("Lifetime: 空写入仍纳入关闭排空", EmptyWrite),
        ("Lifetime: 关闭不依赖调用方同步上下文", Context),
        ("Lifetime: 取消调用方关闭等待不会提前释放", CancelCloseAwait),
        ("Lifetime: 丢弃设备和 Task 后在途会话仍保活", RetainedSession),
        ("System: 设备关闭通过真实 CancelIoEx 排空命名管道读取", SystemShutdown),
        ("Connection: 旧会话排空后重开，迟到移除和到达不影响新会话", ConnectionReconnect),
        ("Connection: 重扫使真实挂起读取结束并释放句柄", ConnectionInvalidated),
        ("Connection: 打开失败可重试，其他接口和已移除编号不能打开会话", ConnectionRetry),
    ];

    private static void PreCanceled()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        var token = new CancellationToken(canceled: true);
        AssertCanceled(fake.Device.ReadAsync(fake.Input, request.Memory.Memory, token), token);
        AssertCanceled(fake.Device.WriteAsync(fake.Output, request.Memory.Memory, token), token);
        Check.Equal(0, request.Memory.PinCalls);
    }

    private static void CancelDuringPin()
    {
        using var fake = new FakeDevice();
        using var source = new CancellationTokenSource();
        Request request = fake.CreateRequest();
        request.Memory.BeforePin = source.Cancel;
        AssertCanceled(request.Start(token: source.Token), source.Token);
        Check.Equal(0, request.SubmitCalls);
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.Equal(0, fake.CancelCalls);
    }

    private static void CancelDuringSubmit() => CancelOutcome(0, 995, duringSubmit: true);

    private static void CancelOutcome(int cancelError, int completionError, bool isRead = true, bool duringSubmit = false)
    {
        using var fake = new FakeDevice();
        using var source = new CancellationTokenSource();
        Request request = fake.CreateRequest();
        var canceledAddress = new TaskCompletionSource<nint>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        if (duringSubmit) request.BeforeSubmitReturn = source.Cancel;
        Task<int> transfer = request.Start(isRead: isRead, token: source.Token, cancel: overlapped =>
        {
            Interlocked.Increment(ref calls);
            canceledAddress.TrySetResult((nint)overlapped);
            Marshal.SetLastPInvokeError(cancelError);
            return cancelError == 0;
        });
        source.Cancel();
        nint address = canceledAddress.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check.True(address != 0 && address == request.SubmittedAddress);
        Check.True(!transfer.IsCompleted && request.Memory.IsPinned && !request.Event!.IsClosed);
        Check.Equal(0, fake.CancelCalls);
        request.Complete(completionError);

        if (cancelError == 0 && completionError == 995)
            AssertCanceled(transfer, source.Token);
        else if (completionError != 0 || cancelError == 5)
        {
            var error = Check.Throws<UsbException>(() => request.Result());
            Check.Equal(completionError == 0 ? "CancelIoEx" : "WinUsb_GetOverlappedResult", error.Operation);
            Check.Equal(completionError == 0 ? cancelError : completionError, error.NativeErrorCode);
            Check.Equal((byte?)request.SubmitPipeId, error.PipeId);
        }
        else
            Check.Equal(3, request.Result());
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.Equal(1, calls);
    }

    private static void CloseDuringTargetedCancel()
    {
        using var fake = new FakeDevice();
        using var source = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        Request request = fake.CreateRequest();
        Task<int> transfer = request.Start(token: source.Token, cancel: _ =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)));
            fake.CheckLive();
            return true;
        });
        Task cancel = Task.Run(source.Cancel);
        Task close;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            close = fake.Device.DisposeAsync().AsTask();
            request.Complete(995);
            Check.Equal(1, fake.CancelCalls);
            Check.True(!close.IsCompleted && !fake.File.IsClosed && request.Memory.IsPinned);
        }
        finally { resume.Set(); }
        Finish(cancel);
        AssertCanceled(transfer, source.Token);
        Finish(close);
        Check.True(fake.File.IsClosed);
        Check.Equal(1, request.Memory.UnpinCalls);
    }

    private static void LateCancellation()
    {
        using var fake = new FakeDevice();
        using var source = new CancellationTokenSource();
        Request request = fake.CreateRequest();
        int calls = 0;
        request.Start(token: source.Token, cancel: _ => { calls++; return true; });
        request.Complete();
        Check.Equal(3, request.Result());
        source.Cancel();
        Check.Equal(0, calls);
    }

    private static void AssertCanceled(Task<int> transfer, CancellationToken token)
    {
        var error = Check.Throws<OperationCanceledException>(() => Finish(transfer));
        Check.Equal(token, error.CancellationToken);
        Check.True(transfer.IsCanceled);
    }

    private static void PublicValidation()
    {
        using var fake = new FakeDevice();
        Check.Throws<ArgumentNullException>(() => fake.Device.ReadAsync(null!, Memory<byte>.Empty));
        Check.Throws<ArgumentException>(() => fake.Device.ReadAsync(fake.Output, Memory<byte>.Empty));
        Check.Throws<ArgumentException>(() => fake.Device.WriteAsync(fake.Input, ReadOnlyMemory<byte>.Empty));

        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Device.ReadAsync(fake.Input, new byte[8]));
        Check.Throws<ObjectDisposedException>(() => fake.Device.WriteAsync(fake.Output, new byte[8]));
    }

    private static void ReadSlice()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        request.Memory.GetSpan().Fill(0xCC);
        request.OnSuccessfulQuery = (data, count) => new Span<byte>(data, (int)count).Fill(0xA5);
        request.Start(buffer: request.Memory.Memory.Slice(2, 6));
        Check.True(!request.Task!.IsCompleted);
        Check.Equal((uint)6, request.SubmitLength);
        Check.Equal((byte)0x81, request.SubmitPipeId);
        request.Complete();

        Check.Equal(3, request.Result());
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.True(request.Memory.GetSpan()[..8].SequenceEqual(
            new byte[] { 0xCC, 0xCC, 0xA5, 0xA5, 0xA5, 0xCC, 0xCC, 0xCC }));
    }

    private static void WriteSlice()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        byte[] packet = [0xEE, 0x10, 0x20, 0x30, 0x40, 0xEE];
        packet.AsSpan().CopyTo(request.Memory.GetSpan());
        ReadOnlyMemory<byte> payload = request.Memory.Memory.Slice(1, 4);
        byte[]? sent = null;
        request.OnSuccessfulQuery = (data, _) => sent = new ReadOnlySpan<byte>(data, 4).ToArray();
        request.Start(isRead: false, buffer: payload);
        request.Complete();

        Check.Equal(3, request.Result());
        Check.Equal((byte)0x02, request.SubmitPipeId);
        Check.Equal((uint)4, request.SubmitLength);
        Check.True(sent.AsSpan().SequenceEqual(packet.AsSpan(1, 4)));
        Check.Equal(1, request.SubmitCalls);
        Check.True(request.Memory.GetSpan()[..packet.Length].SequenceEqual(packet));
    }

    private static void CloseDuringPin()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        Task? closing = null;
        request.Memory.BeforePin = () => closing = fake.Device.DisposeAsync().AsTask();
        request.Start();

        Check.Throws<ObjectDisposedException>(() => request.Result());
        Finish(closing!);
        Check.True(fake.File.IsClosed && request.WaitForEventRelease());
        Check.Equal(0, fake.CancelCalls);
        Check.Equal(0, request.SubmitCalls);
        Check.Equal(1, request.Memory.UnpinCalls);
    }

    private static void Idle()
    {
        using var fake = new FakeDevice();
        Finish(fake.Device.DisposeAsync().AsTask());
        Finish(fake.Device.DisposeAsync().AsTask());
        fake.Device.Dispose();
        Check.True(fake.Device.IsDisposed && fake.File.IsClosed);
        Check.Equal(0, fake.CancelCalls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void ShutdownOrder()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        Check.True(fake.Device.IsDisposed);
        Check.Equal(1, fake.CancelCalls);
        AssertPending(close, fake, request);
        request.Complete(995);
        Check.Equal(995, Check.Throws<UsbException>(() => request.Result()).NativeErrorCode);
        Finish(close);
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.True(request.WaitForEventRelease() && fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void SynchronousClose()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        Task close = Task.Factory.StartNew(fake.Device.Dispose, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Check.True(fake.CancelCalled.Wait(TimeSpan.FromSeconds(5)));
            AssertPending(close, fake, request);
        }
        finally { request.Complete(); Finish(close); }
        Check.Equal(3, request.Result());
    }

    private static void StopAdmission()
    {
        using var fake = new FakeDevice();
        Request accepted = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        using var memory = new CountingMemory(fake);
        Check.Throws<ObjectDisposedException>(() => fake.Device.TransferAsyncCore(fake.Input,
            memory.Memory, true, fake.GetCurrent, accepted.Submit, accepted.Query));
        Check.Throws<ObjectDisposedException>(() => fake.Device.ReadCore(fake.Input,
            new byte[1], fake.GetCurrent, accepted.Submit));
        Check.Throws<ObjectDisposedException>(() => fake.Device.QueryEndpoints());
        Check.Equal(0, memory.PinCalls);
        Check.Equal(1, fake.SettingCalls);
        accepted.Complete();
        Finish(close);
    }

    private static void RecoverDuringPin()
    {
        using var fake = new FakeDevice();
        var request = fake.CreateRequest();
        request.Memory.BeforePin = () => Finish(fake.Device.MaintainPipeCore(fake.Input, true, false, fake.GetCurrent,
            (_, _) => throw new Exception("未投递请求不应中止。"), (_, _) => true, (_, _) => throw new Exception()));
        request.Start();
        Check.Throws<InvalidOperationException>(() => request.Result());
        Check.Equal(0, request.SubmitCalls);
        Check.Equal(1, request.Memory.UnpinCalls);
    }

    private static void RawIoDuringPin()
    {
        bool raw = false;
        using var fake = new FakeDevice(getReadPolicy: (nint h, byte p, uint key, ref uint size, void* value) =>
        {
            if (key == 7) *(byte*)value = raw ? (byte)1 : (byte)0;
            else *(uint*)value = 4096;
            return true;
        });
        Request request = fake.CreateRequest();
        request.Memory.BeforePin = () => fake.Device.SetBooleanPolicyCore(fake.Input, UsbBooleanPipePolicy.RawIo, true,
            fake.GetCurrent, (h, p, id, size, data) => { raw = true; return true; });
        request.Start();
        Check.Throws<ArgumentOutOfRangeException>(() => request.Result());
        Check.Equal(0, request.SubmitCalls);
        Check.Equal(1, request.Memory.UnpinCalls);
    }

    private static UsbSharp.Descriptors.UsbConfigurationDescriptor SettingDescriptor(byte number, params byte[] settings)
    {
        List<byte> bytes = [9, 2, (byte)(9 + settings.Length * 23), 0, 1, 1, 0, 0x80, 50];
        foreach (byte setting in settings)
            bytes.AddRange([9, 4, number, setting, 2, 0xff, 0, 0, 0,
                7, 5, 0x81, 2, 64, 0, 0, 7, 5, 0x02, 2, 64, 0, 0]);
        return UsbSharp.Descriptors.UsbConfigurationDescriptor.Parse(bytes.ToArray());
    }

    private static void CacheAfterConfirmation()
    {
        using var fake = new FakeDevice();
        fake.Device.ConfigureAlternateQueryExperiment(SettingDescriptor(0, 7), count: true);
        Request request = fake.CreateRequest();
        bool Failed(nint handle, out byte setting) { setting = 7; Marshal.SetLastPInvokeError(31); return false; }
        bool Mismatch(nint handle, out byte setting) { setting = 1; return true; }
        Check.Throws<UsbException>(() => request.Start(empty: true, current: Failed));
        Check.Throws<InvalidOperationException>(() => request.Start(empty: true, current: Mismatch));
        Check.Equal(0, request.Start(empty: true).GetAwaiter().GetResult());
        // 同一接口的 OUT 命中 IN 确认的设置，命中后仍通过正常提交流程。
        Request write = fake.CreateRequest();
        write.Start(isRead: false, current: Failed);
        write.Complete();
        Check.Equal(3, write.Result());
        Check.Equal(3L, fake.Device.ReadAlternateQueryCount());
    }

    private static void QueryWithoutSingleSetting()
    {
        foreach (var descriptor in new[] { SettingDescriptor(0, 7, 1), SettingDescriptor(1, 7) })
        {
            using var fake = new FakeDevice();
            fake.Device.ConfigureAlternateQueryExperiment(descriptor, count: true);
            Request request = fake.CreateRequest();
            request.Start(empty: true).GetAwaiter().GetResult();
            bool Changed(nint h, out byte setting) { setting = 1; return true; }
            Check.Throws<InvalidOperationException>(() => request.Start(empty: true, current: Changed));
            Check.Equal(2L, fake.Device.ReadAlternateQueryCount());
        }
    }

    private static void SwitchError()
    {
        using var fake = new FakeDevice();
        var read = fake.Start();
        Finish(fake.Device.SetAlternateSettingCore(null, 1, (_, _) => true,
            (_, _) => { read.Complete(995); return true; }));
        var ex = Check.Throws<UsbException>(() => read.Result());
        Check.True(ex.Error == UsbError.InterfaceChanged && ex.NativeErrorSource == UsbNativeErrorSource.Win32);
        Check.Equal(995, ex.NativeErrorCode);
        Check.Equal((byte?)0x81, ex.PipeId);
        Check.Equal(1, read.Memory.UnpinCalls);
    }

    private static void SwitchDuringPin(bool reuse)
    {
        using var fake = new FakeDevice();
        if (reuse)
        {
            fake.Device.ConfigureAlternateQueryExperiment(SettingDescriptor(0, 7), count: true);
            fake.CreateRequest().Start(empty: true).GetAwaiter().GetResult();
        }
        Request request = fake.CreateRequest();
        request.Memory.BeforePin = () =>
        {
            bool Set(nint h, byte value) => true;
            bool Abort(nint h, byte pipe) => throw new Exception("准备中的请求还未投递。");
            Finish(fake.Device.SetAlternateSettingCore(null, 1, Set, Abort));
            Finish(fake.Device.SetAlternateSettingCore(null, 7, Set, Abort));
        };
        request.Start();
        Check.Throws<InvalidOperationException>(() => request.Result());
        Check.Equal(0, request.SubmitCalls);
        Check.Equal(1, request.Memory.UnpinCalls);
        if (reuse)
        {
            Check.Equal(1, fake.SettingCalls);
            fake.RefreshEndpoints();
            fake.CreateRequest().Start(empty: true).GetAwaiter().GetResult();
            Check.Equal(2, fake.SettingCalls);
        }
    }

    private static void ConcurrentPipes()
    {
        using var fake = new FakeDevice();
        Request input = fake.CreateRequest();
        Request output = fake.CreateRequest();
        using var preparingInput = new ManualResetEventSlim();
        using var resumeInput = new ManualResetEventSlim();
        input.Memory.BeforePin = () =>
        {
            preparingInput.Set();
            Check.True(resumeInput.Wait(TimeSpan.FromSeconds(15)));
        };
        Task startInput = Task.Factory.StartNew(() => { input.Start(); }, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Check.True(preparingInput.Wait(TimeSpan.FromSeconds(5)));
            output.Start(isRead: false);
            Check.Equal(1, output.SubmitCalls);
        }
        finally { resumeInput.Set(); Finish(startInput); }

        Check.True(input.SubmittedAddress != output.SubmittedAddress);
        Check.Equal((byte)0x81, input.SubmitPipeId);
        Check.Equal((byte)0x02, output.SubmitPipeId);
        input.Complete(121);
        var error = Check.Throws<UsbException>(() => input.Result());
        Check.Equal(121, error.NativeErrorCode);
        Check.Equal((byte?)0x81, error.PipeId);
        Check.True(!output.Task!.IsCompleted && output.Memory.IsPinned);
        output.Complete();
        Check.Equal(3, output.Result());
    }

    private static void PolicyBetweenSubmissions()
    {
        using var fake = new FakeDevice();
        uint driverPolicy = 100;
        uint firstObserved = 0, secondObserved = 0;
        Request first = fake.CreateRequest(), second = fake.CreateRequest();
        first.BeforeSubmitReturn = () => firstObserved = driverPolicy;
        second.BeforeSubmitReturn = () => secondObserved = driverPolicy;
        first.Start();
        fake.Device.SetPipeTimeoutCore(fake.Input, 250, fake.GetCurrent, (handle, pipe, policy, length, value) =>
        {
            Check.Equal(fake.Input.PipeId, pipe);
            driverPolicy = *(uint*)value;
            return true;
        });
        second.Start();
        Check.Equal(100u, firstObserved);
        Check.Equal(250u, secondObserved);
        Check.True(!first.Task!.IsCompleted && !second.Task!.IsCompleted);
        first.Complete();
        second.Complete();
        Check.Equal(3, first.Result());
        Check.Equal(3, second.Result());
    }

    // 让另一个线程停在指定的原生入口，记录传输能否在放行该入口之前完成。
    private static bool CompletesDuringCall(Task transfer, Action signalTransfer, Action<Action> call)
    {
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        Task worker = Task.Factory.StartNew(() => call(() =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(15)));
        }), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            signalTransfer();
            // WaitAny 只观察任务是否结束，原生成功或失败由用例分别断言。
            return Task.WaitAny([transfer], TimeSpan.FromSeconds(5)) == 0;
        }
        finally { resume.Set(); Finish(worker); }
    }

    private static void CompletionDuringPolicy()
    {
        using var fake = new FakeDevice();
        Request input = fake.Start();
        bool completed = CompletesDuringCall(input.Task!, () => input.Complete(121), block =>
            fake.Device.SetPipeTimeoutCore(fake.Output, 250, fake.GetCurrent,
                (handle, pipe, policy, length, value) => { block(); return true; }));
        var error = Check.Throws<UsbException>(() => input.Result());
        Check.Equal(121, error.NativeErrorCode);
        Check.Equal((byte?)fake.Input.PipeId, error.PipeId);
        Check.True(completed, "IN 的错误结果被 OUT 策略设置阻塞。");
    }

    private static void CompletionDuringClose()
    {
        using var fake = new FakeDevice();
        Request input = fake.Start();
        bool completed = CompletesDuringCall(input.Task!, () => input.Complete(), block =>
        {
            fake.BeforeCancelReturn = () => { block(); fake.CheckLive(); };
            fake.Device.Dispose();
        });
        Check.Equal(3, input.Result());
        Check.True(completed, "关闭正在发起取消时，已成功的传输仍在等待设备锁。");
        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void SystemSyncRead(bool closeDuringRead) => WithSystemPipe((fake, server) =>
    {
        using var waiting = new ManualResetEventSlim();
        using var cancelled = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        byte[] reply = new byte[8];
        Task<int> read = Task.Run(() => fake.Device.ReadCore(fake.Input, reply, fake.GetCurrent,
            (h, id, data, length, count, ov) => PipeIo.ReadFile(fake.File, data, length, count, ov), WaitForRead));
        Task? close = null;
        try
        {
            Check.True(waiting.Wait(TimeSpan.FromSeconds(5)), "同步读取未进入完成等待。");
            if (closeDuringRead)
            {
                close = Task.Run(() => fake.Device.DisposeAsync().AsTask());
                Check.True(cancelled.Wait(TimeSpan.FromSeconds(5)), "关闭未中止挂起读取。");
                Check.True(fake.Device.IsDisposed && !close.IsCompleted);
                fake.CheckLive();
                Check.Throws<ObjectDisposedException>(() => fake.Device.Write(fake.Output, [1]));
                release.Set();
                var error = Check.Throws<UsbException>(() => Finish(read));
                Check.Equal(995, error.NativeErrorCode);
                Check.Equal((byte?)0x81, error.PipeId);
                Finish(close);
                Check.True(fake.File.IsClosed);
                return;
            }

            Task<int> write = Task.Run(() => fake.Device.TransferAsyncCore(fake.Output, new byte[] { 0x42 },
                false, fake.GetCurrent, (h, id, data, length, count, ov) => PipeIo.WriteFile(fake.File, data, length, count, ov),
                (nint h, NativeOverlapped* ov, out uint count) => PipeIo.GetOverlappedResult(fake.File, ov, out count, false)));
            byte[] command = new byte[1];
            Check.Equal(1, server.ReadAsync(command.AsMemory()).AsTask().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Finish(write);
            Check.Equal(1, write.Result);
            Check.Equal((byte)0x42, command[0]);
            server.WriteByte(0xa5);
            Finish(read);
            Check.Equal(1, read.Result);
            Check.Equal((byte)0xa5, reply[0]);
        }
        finally
        {
            release.Set();
            server.Dispose(); // 即使断言失败也让系统结束读取，并在信号释放前等工作线程退出。
            try { Finish(read); } catch (UsbException) { }
            if (close is not null) Finish(close);
        }

        bool WaitForRead(nint handle, NativeOverlapped* ov, out uint count)
        {
            waiting.Set();
            bool ok = PipeIo.GetOverlappedResult(fake.File, ov, out count, true);
            int error = ok ? 0 : Marshal.GetLastPInvokeError();
            if (closeDuringRead && error == 995)
            {
                cancelled.Set();
                Check.True(release.Wait(TimeSpan.FromSeconds(5)));
            }
            Marshal.SetLastPInvokeError(error);
            return ok;
        }
    });

    private static void SystemCompletionDuringWrite() => WithSystemPipe((fake, server) =>
    {
        Request input = fake.Start();
        Check.True(!input.Task!.IsCompleted);
        bool completed = CompletesDuringCall(input.Task, () => server.WriteByte(0xA5), block =>
        {
            int sent = fake.Device.WriteCore(fake.Output, new byte[1], fake.GetCurrent,
                (handle, pipe, data, length, count, overlapped) => { block(); return true; },
                (nint handle, NativeOverlapped* ov, out uint count) => { count = 1; return true; });
            Check.Equal(1, sent);
        });
        Check.Equal(1, input.Result());
        Check.Equal((byte)0xA5, input.Memory.GetSpan()[0]);
        Check.True(completed, "真实读取的结果被另一条管道的同步写入阻塞。");
    });

    private static void MultipleRequests()
    {
        using var fake = new FakeDevice();
        Request first = fake.Start(), second = fake.Start(), third = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        third.Complete();
        Check.Equal(3, third.Result());
        second.Complete(995);
        Check.Throws<UsbException>(() => second.Result());
        AssertPending(close, fake, first);
        first.Complete();
        Finish(close);
        Check.Equal(1, fake.CancelCalls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void ConcurrentClose()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        Task first = fake.Device.DisposeAsync().AsTask();
        Task second = fake.Device.DisposeAsync().AsTask();
        Task[] more = Enumerable.Range(0, 12).Select(index => index % 2 == 0
            ? Task.Run(fake.Device.Dispose)
            : Task.Run(() => fake.Device.DisposeAsync().AsTask())).ToArray();
        AssertPending(first, fake, request);
        Check.True(!second.IsCompleted);
        request.Complete();
        Finish(Task.WhenAll(more.Append(first).Append(second)));
        Check.Equal(1, fake.CancelCalls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void AlreadyCompleted()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        request.Complete();
        Check.Equal(3, request.Result());
        fake.Device.Dispose();
        Check.Equal(0, fake.CancelCalls);
    }

    private static void CancelNotFound()
    {
        using var fake = new FakeDevice { CancelError = 1168 };
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        AssertPending(close, fake, request);
        request.Complete();
        Finish(close);
        Check.Equal(3, request.Result());
    }

    private static void CancelFailure()
    {
        using var fake = new FakeDevice { CancelError = 5 };
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        AssertPending(close, fake, request);
        request.Complete();
        var error = Check.Throws<UsbException>(() => Finish(close));
        Check.Equal("CancelIoEx", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.True(fake.File.IsClosed);
        Check.Equal(3, request.Result());
        Check.True(ReferenceEquals(error, Check.Throws<UsbException>(fake.Device.Dispose)));
        Check.Equal(1, fake.CancelCalls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void CancelException()
    {
        using var fake = new FakeDevice { ThrowCancel = true };
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        AssertPending(close, fake, request);
        request.Complete(995);
        Check.Throws<UsbException>(() => request.Result());
        Check.Equal("模拟取消入口异常。", Check.Throws<InvalidOperationException>(() => Finish(close)).Message);
        Check.True(fake.File.IsClosed);
    }

    private static void SuccessfulCompletionAfterCancel()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        request.Complete();
        Check.Equal(3, request.Result());
        Finish(close);
    }

    private static void CloseDuringSubmit()
    {
        using var fake = new FakeDevice();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var closing = new ManualResetEventSlim();
        Request request = fake.CreateRequest();
        request.BeforeSubmitReturn = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)));
            Check.Equal(0, fake.CancelCalls);
            Check.True(!fake.File.IsClosed);
        };
        Task start = Task.Run(() => { request.Start(); });
        Task? close = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            close = Task.Factory.StartNew(() =>
            {
                closing.Set();
                fake.Device.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check.True(closing.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!fake.CancelCalled.Wait(TimeSpan.FromMilliseconds(100)));
        }
        finally
        {
            resume.Set();
            Finish(start);
            Check.True(fake.CancelCalled.Wait(TimeSpan.FromSeconds(5)));
            request.Complete();
            if (close is not null) Finish(close);
        }
        Check.Equal(1, fake.CancelCalls);
    }

    private static void CloseDuringQuery()
    {
        using var fake = new FakeDevice();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        Request request = fake.Start();
        request.BeforeQueryReturn = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0);
        };
        request.Complete();
        Task? close = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            close = fake.Device.DisposeAsync().AsTask();
            AssertPending(close, fake, request);
        }
        finally { resume.Set(); if (close is not null) Finish(close); }
        Check.Equal(3, request.Result());
    }

    private static void Immediate()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        request.Immediate = true;
        request.CompletionError = 0;
        Check.Equal(3, request.Start().GetAwaiter().GetResult());
        fake.Device.Dispose();
        Check.Equal(0, fake.CancelCalls);
    }

    private static void SubmitFailure() => FailedStart(request => request.SubmitError = 5, typeof(UsbException));
    private static void SubmitException() => FailedStart(request => request.ThrowSubmit = true, typeof(InvalidOperationException));
    private static void RegistrationFailure() => FailedStart(request => request.FailRegistration = true, typeof(InvalidOperationException));
    private static void PinFailure() => FailedStart(request => request.Memory.ThrowPin = true, typeof(InvalidOperationException));

    private static void FailedStart(Action<Request> configure, Type errorType)
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        configure(request);
        request.Start();
        Check.Equal(errorType, Check.Throws<Exception>(() => request.Result()).GetType());
        fake.Device.Dispose();
        Check.Equal(0, fake.CancelCalls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void FreeException()
    {
        using var fake = new FakeDevice { ThrowFree = true };
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        request.Complete();
        var error = Check.Throws<InvalidOperationException>(() => Finish(close));
        Check.Equal("模拟释放入口异常。", error.Message);
        Check.True(fake.File.IsClosed && request.WaitForEventRelease());
        Check.True(ReferenceEquals(error, Check.Throws<InvalidOperationException>(fake.Device.Dispose)));
        Check.Equal(1, fake.FreeCalls);
    }

    private static void ForeignEndpoint()
    {
        using var fake = new FakeDevice();
        using var other = new FakeDevice();
        Request request = fake.CreateRequest();
        Check.Throws<ArgumentException>(() => request.Start(endpoint: other.Input));
        Check.Equal(0, request.Memory.PinCalls);
        Check.Equal(0, fake.SettingCalls);
    }

    private static void EmptyRead()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        Check.Equal(0, request.Start(empty: true).GetAwaiter().GetResult());
        Check.Equal(0, request.Memory.PinCalls);
        fake.Device.Dispose();
        Check.Equal(0, fake.CancelCalls);
    }

    private static void EmptyWrite()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        request.Start(empty: true, isRead: false);
        Task close = fake.Device.DisposeAsync().AsTask();
        Check.Equal(1, fake.CancelCalls);
        Check.Equal(1, request.SubmitCalls);
        Check.Equal((uint)0, request.SubmitLength);
        request.Complete();
        Finish(close);
        Check.Equal(0, request.Result());
    }

    private static void UnpinClose()
    {
        foreach (bool immediate in new[] { true, false })
        {
            using var fake = new FakeDevice();
            Request request = fake.CreateRequest();
            request.Immediate = immediate;
            if (immediate) request.CompletionError = 0;
            Task? close = null;
            request.Memory.BeforeUnpin = () =>
            {
                Check.Throws<InvalidOperationException>(fake.Device.Dispose);
                // 在关闭开始前尝试同步 SET_INTERFACE，必须在启动管道中止或设置切换前返回。
                Check.Throws<InvalidOperationException>(() => fake.Device.ControlTransfer(0x01, 0x0B, 1, 0, Span<byte>.Empty));
                close = fake.Device.DisposeAsync().AsTask();
                Check.True(!close.IsCompleted);
            };
            var transfer = Task.Run(() => request.Start());
            if (!immediate)
            {
                Check.True(SpinWait.SpinUntil(() => Volatile.Read(ref request.Task) is not null, 5000));
                request.Complete();
            }
            Finish(transfer);
            Finish(close!);
            Check.Equal(1, request.Memory.UnpinCalls);
            Check.Equal(1, fake.FreeCalls);
        }
    }

    private static void Context()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        var previous = SynchronizationContext.Current;
        Task close;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new RejectingContext());
            close = fake.Device.DisposeAsync().AsTask();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        request.Complete();
        Finish(close);
    }

    private static void CancelCloseAwait()
    {
        using var fake = new FakeDevice();
        Request request = fake.Start();
        Task close = fake.Device.DisposeAsync().AsTask();
        using var cancellation = new CancellationTokenSource();
        Task waiting = close.WaitAsync(cancellation.Token);
        cancellation.Cancel();
        Check.Throws<OperationCanceledException>(() => Finish(waiting));
        AssertPending(close, fake, request);
        request.Complete();
        Finish(close);
    }

    private static void RetainedSession()
    {
        using var fake = new FakeDevice();
        Request request = fake.CreateRequest();
        var retained = ForgetSession(fake, request);
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Check.True(retained.Device.TryGetTarget(out UsbDevice? device), "在途请求没有强持有设备会话。");
        Check.True(retained.Request.TryGetTarget(out Task<int>? task));
        fake.Device = device!;
        request.Task = task;
        Check.True(!fake.File.IsClosed && fake.FreeCalls == 0);
        request.Complete();
        Check.Equal(3, request.Result());
        fake.Device.Dispose();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<UsbDevice> Device, WeakReference<Task<int>> Request) ForgetSession(FakeDevice fake, Request request)
    {
        var retained = (new WeakReference<UsbDevice>(fake.Device), new WeakReference<Task<int>>(request.Start()));
        fake.Device = null!;
        request.Task = null;
        return retained;
    }

    private static void SystemWaitTimeout() => WithSystemPipe((fake, server) =>
    {
        Request request = fake.Start();
        Task<int> transfer = request.Task!;
        Check.True(!transfer.IsCompleted);
        Check.Throws<TimeoutException>(() => transfer.WaitAsync(TimeSpan.Zero).GetAwaiter().GetResult());
        Check.True(!transfer.IsCompleted && request.Memory.IsPinned);
        server.WriteByte(0x5A);
        Check.Equal(1, request.Result());
        Check.Equal((byte)0x5A, request.Memory.GetSpan()[0]);
        Check.Equal(1, request.Memory.UnpinCalls);
    });

    private static void SystemShutdown() => WithSystemPipe((fake, _) =>
    {
        Request request = fake.Start();
        Check.True(!request.Task!.IsCompleted, "真实管道读取没有挂起。");
        Finish(fake.Device.DisposeAsync().AsTask());
        Check.Equal(995, Check.Throws<UsbException>(() => request.Result()).NativeErrorCode);
        Check.True(fake.File.IsClosed && request.WaitForEventRelease());
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.Equal(1, fake.FreeCalls);
    });

    private static void ConnectionReconnect()
    {
        using var first = new FakeDevice();
        using var second = new FakeDevice();
        var target = new UsbDeviceInfo("LIFETIME-test", Guid.NewGuid());
        int opens = 0;
        var connection = new UsbDeviceConnection(target, _ => ++opens == 1 ? first.Device : second.Device);
        var initial = new UsbDeviceChange(UsbDeviceChangeKind.Present, target with { DevicePath = "lifetime-test" }, 1);
        var removal = initial with { Kind = UsbDeviceChangeKind.Removed };
        var arrival = initial with { Kind = UsbDeviceChangeKind.Arrived, Generation = 2 };
        Check.True(ReferenceEquals(first.Device, connection.ApplyAsync(initial).AsTask().Result));
        Request request = first.Start();
        var closing = connection.ApplyAsync(removal).AsTask();
        var reopening = connection.ApplyAsync(arrival).AsTask();
        try
        {
            Check.True(first.Device.IsDisposed && !closing.IsCompleted && !reopening.IsCompleted);
            Check.True(request.Memory.IsPinned && !first.File.IsClosed);
            Check.Equal(1, first.CancelCalls);
            Check.Equal(1, opens);
        }
        finally { request.Complete(995); }
        Finish(Task.WhenAll(closing, reopening));
        Check.Equal(995, Check.Throws<UsbException>(() => request.Result()).NativeErrorCode);
        Check.True(first.File.IsClosed && !request.Memory.IsPinned);
        Check.True(ReferenceEquals(second.Device, reopening.Result));
        Check.True(connection.ApplyAsync(removal).AsTask().Result is null);
        Check.True(connection.ApplyAsync(initial).AsTask().Result is null);
        Check.True(connection.ApplyAsync(arrival).AsTask().Result is null);
        Check.Equal(2, opens);
        Check.True(!second.Device.IsDisposed);
        Finish(connection.DisposeAsync().AsTask());
        Check.True(second.File.IsClosed);
        Check.Throws<ObjectDisposedException>(() => Finish(connection.ApplyAsync(arrival).AsTask()));
    }

    private static void ConnectionInvalidated() => WithSystemPipe((fake, _) =>
    {
        var target = new UsbDeviceInfo(fake.Device.DevicePath, Guid.NewGuid());
        var connection = new UsbDeviceConnection(target, _ => fake.Device);
        var initial = new UsbDeviceChange(UsbDeviceChangeKind.Present, target, 7);
        Finish(connection.ApplyAsync(initial).AsTask());
        var request = fake.Start();
        Check.True(!request.Task!.IsCompleted && request.Memory.IsPinned);
        Finish(connection.ApplyAsync(initial with { Kind = UsbDeviceChangeKind.Invalidated }).AsTask());
        Check.Equal(995, Check.Throws<UsbException>(() => request.Result()).NativeErrorCode);
        Check.Equal(1, request.Memory.UnpinCalls);
        Check.True(fake.File.IsClosed && request.WaitForEventRelease());
        Finish(connection.DisposeAsync().AsTask());
    });

    private static void ConnectionRetry()
    {
        using var fake = new FakeDevice();
        var target = new UsbDeviceInfo(fake.Device.DevicePath, Guid.NewGuid());
        int attempts = 0;
        var failure = new UsbException("CreateFileW", 2);
        var connection = new UsbDeviceConnection(target, _ => ++attempts == 1 ? throw failure : fake.Device);
        var arrival = new UsbDeviceChange(UsbDeviceChangeKind.Arrived, target, 3);
        Finish(connection.ApplyAsync(arrival with { Device = target with { InterfaceClassGuid = Guid.NewGuid() } }).AsTask());
        Finish(connection.ApplyAsync(arrival with { Device = target with { DevicePath = "other" } }).AsTask());
        Check.Equal(0, attempts);
        Check.True(ReferenceEquals(failure, Check.Throws<UsbException>(() => Finish(connection.ApplyAsync(arrival).AsTask()))));
        Check.True(ReferenceEquals(fake.Device, connection.ApplyAsync(arrival).AsTask().Result));
        Finish(connection.ApplyAsync(arrival with { Kind = UsbDeviceChangeKind.Removed }).AsTask());
        Check.True(connection.ApplyAsync(arrival).AsTask().Result is null);
        Check.Equal(2, attempts);
        Finish(connection.DisposeAsync().AsTask());
    }

    private static void SystemTargetedCancel() => WithSystemPipe((fake, server) =>
    {
        using var source = new CancellationTokenSource();
        Request first = fake.Start();
        Request second = fake.CreateRequest();
        Task<int> target = second.Start(token: source.Token);
        Check.True(!first.Task!.IsCompleted && !target.IsCompleted);
        source.Cancel();
        AssertCanceled(target, source.Token);
        Check.Equal(1, second.Memory.UnpinCalls);
        Check.True(!first.Task.IsCompleted && first.Memory.IsPinned);
        server.WriteByte(0xA5);
        Check.Equal(1, first.Result());
        Check.Equal((byte)0xA5, first.Memory.GetSpan()[0]);
    });

    private static void SystemPoolReuse(bool centralized) => WithSystemPipe((fake, server) =>
    {
        if (centralized) fake.Device.EnableDeviceCompletionWaitExperiment();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        server.WriteAsync(new byte[] { 0x41 }, deadline.Token).AsTask().GetAwaiter().GetResult();
        var first = fake.CreateRequest();
        first.Start(pooled: true);
        Check.True(first.CompletedInline, "已缓冲的数据应走 ReadFile 立即完成路径。");
        Check.Equal(1, first.Result());
        Check.Equal((byte)0x41, first.Memory.GetSpan()[0]);

        using var query = new ManualResetEventSlim();
        var next = fake.CreateRequest();
        next.AfterIncompleteQuery = query.Set;
        var read = next.Start(pooled: true);
        Check.Equal(first.SignalHandle, next.SignalHandle);
        Check.True(!next.CompletedInline && next.Memory.IsPinned);
        // 让上一笔的通知迟到，实际查询必须仍向 Windows 得到未完成。
        Check.True(Kernel32Native.SetEvent(first.SignalHandle));
        Check.True(query.Wait(TimeSpan.FromSeconds(5)));
        Check.True(!read.IsCompleted && next.Memory.IsPinned);
        server.WriteByte(0x42);
        Check.Equal(1, next.Result());
        Check.Equal((byte)0x42, next.Memory.GetSpan()[0]);
        Check.Equal(1, first.Memory.UnpinCalls);
        Check.Equal(1, next.Memory.UnpinCalls);
    }, bufferSize: 4096);

    private static void SystemPoolCancelAndClose() => WithSystemPipe((fake, _) =>
    {
        using var stop = new CancellationTokenSource();
        var keep = fake.CreateRequest();
        var other = fake.CreateRequest();
        var keepRead = keep.Start(pooled: true);
        var target = other.Start(token: stop.Token, pooled: true);
        Check.True(!keepRead.IsCompleted && !target.IsCompleted && keep.SignalHandle != other.SignalHandle);
        stop.Cancel();
        AssertCanceled(target, stop.Token);
        Check.Equal(1, other.Memory.UnpinCalls);
        Check.True(!keepRead.IsCompleted && keep.Memory.IsPinned);

        var reused = fake.CreateRequest();
        reused.Start(pooled: true);
        Check.Equal(other.SignalHandle, reused.SignalHandle);
        Finish(fake.Device.DisposeAsync().AsTask());
        Check.Equal(995, Check.Throws<UsbException>(() => keep.Result()).NativeErrorCode);
        Check.Equal(995, Check.Throws<UsbException>(() => reused.Result()).NativeErrorCode);
        Check.Equal(1, keep.Memory.UnpinCalls);
        Check.Equal(1, reused.Memory.UnpinCalls);
        Check.True(fake.File.IsClosed);
    });

    private static void PortInlineRead() => WithSystemPipe((fake, server) =>
    {
        fake.Device.EnablePipeCompletionPort();
        for (int i = 0; i < 32; i++)
        {
            server.WriteByte((byte)i);
            var read = fake.CreateRequest();
            read.Start(pooled: true);
            Check.Equal(1, read.Result());
            Check.True(read.CompletedInline);
            Check.Equal((byte)i, read.Memory.GetSpan()[0]);
            Check.Equal(1, read.Memory.UnpinCalls);
        }
    }, bufferSize: 4096);

    private static void PortBlockedConsumer() => WithSystemPipe((fake, server) =>
    {
        fake.Device.EnablePipeCompletionPort();
        var first = fake.CreateRequest();
        var second = fake.CreateRequest();
        byte[] a = new byte[8], b = new byte[8];
        var one = first.Start(pooled: true, buffer: a);
        var two = second.Start(pooled: true, buffer: b);
        using var entered = new ManualResetEventSlim();
        var consumer = one.ContinueWith(_ =>
        {
            entered.Set();
            Check.Equal(1, two.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        server.WriteByte(1);
        Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
        server.WriteByte(2);
        Finish(consumer);
        Check.Equal((byte)1, a[0]);
        Check.Equal((byte)2, b[0]);
    });

    private static void PortArraySubmitFailure() => WithSystemPipe((fake, server) =>
    {
        fake.Device.EnablePipeCompletionPort();
        byte[] data = [0xa1, 0xb2, 0xc3, 0xd4];
        var rejected = fake.CreateRequest();
        rejected.ThrowSubmit = true;
        rejected.Start(pooled: true, buffer: data);
        Check.Throws<InvalidOperationException>(() => rejected.Result());
        Check.Equal(1, rejected.SubmitCalls);

        var next = fake.CreateRequest();
        next.Start(pooled: true, buffer: data.AsMemory(1, 2));
        server.WriteByte(7);
        Check.Equal(1, next.Result());
        Check.True(data.AsSpan().SequenceEqual(new byte[] { 0xa1, 7, 0xc3, 0xd4 }));
        Finish(fake.Device.DisposeAsync().AsTask());
    });

    private static void PortLateCancelAfterReuse() => WithSystemPipe((fake, server) =>
    {
        var pending = new Queue<IThreadPoolWorkItem>();
        fake.Device.EnablePipeCompletionPort(pending.Enqueue);
        using var firstToken = new CancellationTokenSource();
        using var nextToken = new CancellationTokenSource();
        byte[] data = new byte[8];
        var first = fake.CreateRequest();
        Task<int> completed = first.Start(pooled: true, buffer: data, token: firstToken.Token);
        firstToken.Cancel();
        var stale = (OverlappedRequest.PortOperation)pending.Dequeue();
        server.WriteByte(7);
        Check.Equal(1, first.Result());
        var next = fake.CreateRequest();
        int nativeCancels = 0;
        var active = next.Start(pooled: true, buffer: data, token: nextToken.Token, cancel: ov =>
        {
            nativeCancels++;
            return Kernel32Native.CancelIoEx(fake.File, ov);
        });
        nextToken.Cancel();
        var current = (OverlappedRequest.PortOperation)pending.Dequeue();
        Check.True(ReferenceEquals(stale.Request, current.Request));
        Check.True(!ReferenceEquals(completed, active));
        stale.Execute();
        Check.Equal(0, nativeCancels);
        Check.True(!active.IsCompleted);
        current.Execute();
        AssertCanceled(active, nextToken.Token);
        Check.Equal(1, nativeCancels);
        Check.Equal(1, completed.GetAwaiter().GetResult());
    });

    private static void PortArrayCancelAndClose() => WithSystemPipe((fake, server) =>
    {
        fake.Device.EnablePipeCompletionPort();
        using var cancel = new CancellationTokenSource();
        var head = fake.CreateRequest();
        var canceled = fake.CreateRequest();
        var tail = fake.CreateRequest();
        byte[] first = new byte[8];
        head.Start(pooled: true, buffer: first);
        canceled.Start(pooled: true, buffer: new byte[8], token: cancel.Token);
        tail.Start(pooled: true, buffer: new byte[8]);
        cancel.Cancel();
        AssertCanceled(canceled.Task!, cancel.Token);
        Check.True(!head.Task!.IsCompleted && !tail.Task!.IsCompleted);
        server.WriteByte(0x53);
        Check.Equal(1, head.Result());
        Check.Equal((byte)0x53, first[0]);
        Finish(fake.Device.DisposeAsync().AsTask());
        Check.Equal(995, Check.Throws<UsbException>(() => tail.Result()).NativeErrorCode);
    });

    private static void PortReentrantPin() => WithSystemPipe((fake, _) =>
    {
        fake.Device.EnablePipeCompletionPort();
        var read = fake.CreateRequest();
        read.Memory.BeforePin = () =>
        {
            // The setting change resumes on a different thread. Holding the lifecycle
            // lock across user Pin would prevent that change from completing.
            Finish(fake.Device.SetAlternateSettingCore(null, 1, (_, _) => true, (_, _) => true));
        };
        read.Start(pooled: true);
        Check.Throws<InvalidOperationException>(() => read.Result());
        Check.Equal(0, read.SubmitCalls);
        Check.Equal(1, read.Memory.UnpinCalls);
    });

    private static void PortQueryFailure() => WithSystemPipe((fake, server) =>
    {
        fake.Device.EnablePipeCompletionPort();
        var read = fake.CreateRequest();
        var failure = new IOException("IOCP query failure");
        int calls = 0;
        read.BeforeQueryReturn = () => { if (Interlocked.Increment(ref calls) == 1) throw failure; };
        read.Start(pooled: true);
        // Error completions consult the native result. Break the pipe, then let
        // the retry observe the real terminal error before releasing the buffer.
        server.Dispose();
        Check.Throws<UsbException>(() => read.Result());
        Check.Equal(2, calls);
        Check.Equal(1, read.Memory.UnpinCalls);
    });

    private static void SystemFourReadCancel(bool centralized, bool port = false) => WithSystemPipe((fake, server) =>
    {
        using var stop = new CancellationTokenSource();
        if (port) fake.Device.EnablePipeCompletionPort();
        else if (centralized) fake.Device.EnableDeviceCompletionWaitExperiment();
        int target = centralized || port ? 2 : 1;
        Request[] reads = StartFourReads(fake, stop.Token, target, port);
        var completionThreads = new Thread?[reads.Length];
        if (centralized)
        {
            for (int i = 0; i < reads.Length; i++)
            {
                int slot = i;
                reads[i].BeforeQueryReturn = () => completionThreads[slot] = Thread.CurrentThread;
            }
        }
        stop.Cancel();
        AssertCanceled(reads[target].Task!, stop.Token);
        Check.Equal(1, reads[target].Memory.UnpinCalls);
        foreach (int i in Enumerable.Range(0, reads.Length).Where(i => i != target))
        {
            Check.True(!reads[i].Task!.IsCompleted && reads[i].Memory.IsPinned);
            server.WriteByte((byte)(0x41 + i));
            Check.Equal(1, reads[i].Result());
            Check.Equal((byte)(0x41 + i), reads[i].Memory.GetSpan()[0]);
            Check.Equal(1, reads[i].Memory.UnpinCalls);
        }
        if (centralized)
        {
            Check.Equal("UsbSharp native completions", completionThreads[0]?.Name);
            Check.True(completionThreads.All(thread => thread == completionThreads[0]));
        }
    });

    private static void SystemFourReadClose(bool centralized, bool port = false) => WithSystemPipe((fake, _) =>
    {
        if (port) fake.Device.EnablePipeCompletionPort();
        else if (centralized) fake.Device.EnableDeviceCompletionWaitExperiment();
        Request[] reads = StartFourReads(fake, port: port);
        using var queryEntered = new ManualResetEventSlim();
        using var allowQuery = new ManualResetEventSlim();
        // 暂停一笔读取的结果查询，确认关闭仍保留其缓冲区与设备句柄。
        reads[2].BeforeQueryReturn = () =>
        {
            queryEntered.Set();
            Check.True(allowQuery.Wait(TimeSpan.FromSeconds(5)));
        };
        Task close = fake.Device.DisposeAsync().AsTask();
        try
        {
            Check.True(queryEntered.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!close.IsCompleted && !fake.File.IsClosed && fake.FreeCalls == 0);
            Check.True(reads[2].Memory.IsPinned && reads[2].Memory.UnpinCalls == 0);
        }
        finally { allowQuery.Set(); }
        Finish(close);
        foreach (Request read in reads)
        {
            Check.Equal(995, Check.Throws<UsbException>(() => read.Result()).NativeErrorCode);
            Check.Equal(1, read.Memory.UnpinCalls);
        }
        Check.True(fake.File.IsClosed && fake.FreeCalls == 1);
    });

    private static Request[] StartFourReads(FakeDevice fake, CancellationToken targetToken = default, int target = 1, bool port = false)
    {
        var reads = new Request[4];
        for (int i = 0; i < reads.Length; i++)
        {
            reads[i] = fake.CreateRequest();
            reads[i].Start(token: i == target ? targetToken : default, pooled: true);
            Check.True(!reads[i].Task!.IsCompleted && reads[i].Memory.IsPinned);
        }
        if (port) Check.True(reads.All(read => read.SignalHandle == 0));
        else Check.Equal(4, reads.Select(read => read.SignalHandle).Distinct().Count());
        return reads;
    }

    private static void WithSystemPipe(Action<FakeDevice, NamedPipeServerStream> run, int bufferSize = 0)
    {
        string name = $"UsbSharp-shutdown-{Guid.NewGuid():N}";
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous, bufferSize, bufferSize);
        Task connect = server.WaitForConnectionAsync();
        using SafeFileHandle file = Kernel32Native.CreateFile($@"\\.\pipe\{name}",
            NativeConstants.GENERIC_READ | NativeConstants.GENERIC_WRITE, 0, 0,
            NativeConstants.OPEN_EXISTING, NativeConstants.FILE_FLAG_OVERLAPPED, 0);
        Check.True(!file.IsInvalid);
        Finish(connect);
        using var fake = new FakeDevice(file);
        run(fake, server);
    }

    private static void AssertPending(Task close, FakeDevice fake, Request request)
    {
        Check.True(!close.Wait(TimeSpan.FromMilliseconds(100)), "原生收尾前关闭已结束。");
        Check.True(!fake.File.IsClosed && fake.FreeCalls == 0);
        Check.Equal(0, request.Memory.UnpinCalls);
    }

    private static void Finish(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

    private sealed class FakeDevice : IDisposable
    {
        internal readonly SafeFileHandle File;
        internal readonly bool SystemIo;
        internal readonly ManualResetEventSlim CancelCalled = new();
        private readonly List<Request> _requests = [];
        internal UsbDevice Device;
        internal UsbEndpoint Input, Output;
        internal int CancelCalls, FreeCalls, SettingCalls, CancelError;
        internal bool ThrowCancel, ThrowFree;
        internal Action? BeforeCancelReturn;

        internal FakeDevice(SafeFileHandle? file = null, UsbDevice.GetPipePolicyNative? getReadPolicy = null)
        {
            File = file ?? new(123, ownsHandle: false);
            SystemIo = file is not null;
            Device = UsbDevice.OpenCore("lifetime-test", _ => File,
                (SafeFileHandle opened, out nint handle) => { handle = 456; return true; },
                Free, SystemIo ? null : Cancel, getReadPolicy ?? Check.RawIoDisabled);
            (Input, Output) = QueryEndpoints();
        }

        internal void RefreshEndpoints() => (Input, Output) = QueryEndpoints();

        private (UsbEndpoint, UsbEndpoint) QueryEndpoints()
        {
            var endpoints = Device.QueryEndpointsCore(0,
                (nint handle, byte index, out UsbInterfaceDescriptor descriptor) =>
                { descriptor = new() { AlternateSetting = 7, NumEndpoints = 2 }; return true; },
                (nint handle, byte setting, byte index, out WinUsbPipeInformation pipe) =>
                { pipe = new() { PipeType = UsbPipeType.Bulk, PipeId = index == 0 ? (byte)0x81 : (byte)0x02 }; return true; });
            return (endpoints[0], endpoints[1]);
        }

        internal Request CreateRequest() { var request = new Request(this); _requests.Add(request); return request; }
        internal Request Start() { Request request = CreateRequest(); request.Start(); return request; }
        internal void CheckLive() => Check.True(!File.IsClosed && FreeCalls == 0, "在途操作的设备句柄被提前释放。");
        internal bool GetCurrent(nint handle, out byte setting)
        { CheckLive(); SettingCalls++; setting = 7; return true; }

        private bool Cancel(SafeFileHandle file)
        {
            Check.True(ReferenceEquals(File, file));
            CheckLive();
            Interlocked.Increment(ref CancelCalls);
            CancelCalled.Set();
            BeforeCancelReturn?.Invoke();
            if (ThrowCancel) throw new InvalidOperationException("模拟取消入口异常。");
            Marshal.SetLastPInvokeError(CancelError == 0 ? 5 : CancelError);
            return CancelError == 0;
        }

        private bool Free(nint handle)
        {
            Check.Equal((nint)456, handle);
            CheckLive();
            foreach (Request request in _requests)
            {
                Check.True(!request.Memory.IsPinned);
            }
            Interlocked.Increment(ref FreeCalls);
            if (ThrowFree) throw new InvalidOperationException("模拟释放入口异常。");
            return true;
        }

        public void Dispose()
        {
            foreach (Request request in _requests)
            {
                if (request.Task is not null)
                {
                    if (!request.Task.IsCompleted && !SystemIo) request.Complete();
                    if (!request.Task.IsCompleted && SystemIo) Kernel32Native.CancelIoEx(File, null);
                    try { request.Result(); } catch (Exception) when (request.Task.IsCompleted) { }
                }
                ((IDisposable)request.Memory).Dispose();
            }
            try { Device?.Dispose(); } catch (Exception) when (File.IsClosed) { }
            // Unregister(null) 不等待线程池交还它持有的 SafeWaitHandle 引用。
            // 驱动终态和 Unpin 已在 Free 处验证，此处再确认事件最终关闭。
            foreach (Request request in _requests)
                Check.True(request.WaitForEventRelease(), "请求已经排空，事件句柄仍未关闭。");
            CancelCalled.Dispose();
        }
    }

    private sealed class Request(FakeDevice owner)
    {
        internal readonly CountingMemory Memory = new(owner);
        internal Task<int>? Task;
        internal SafeWaitHandle? Event;
        internal int CompletionError = 996, SubmitError = 997, SubmitCalls;
        internal uint SubmitLength;
        internal nint SubmittedAddress;
        internal byte SubmitPipeId;
        internal delegate void InspectData(byte* data, uint count);
        internal InspectData? OnSuccessfulQuery;
        private byte* _buffer;
        internal bool Immediate, FailRegistration, ThrowSubmit;
        internal Action? BeforeSubmitReturn, BeforeQueryReturn, AfterIncompleteQuery;
        private nint _eventHandle;
        internal nint SignalHandle => _eventHandle;
        internal bool CompletedInline;
        private int _completionSent;

        internal Task<int> Start(bool empty = false, bool isRead = true, UsbEndpoint? endpoint = null,
            ReadOnlyMemory<byte>? buffer = null, CancellationToken token = default, OverlappedRequest.CancelNative? cancel = null, bool pooled = false, UsbDevice.GetCurrentSetting? current = null)
            => Task = owner.Device.TransferAsyncCore(endpoint ?? (isRead ? owner.Input : owner.Output),
                buffer ?? (empty ? Memory.Memory[..0] : Memory.Memory), isRead, current ?? owner.GetCurrent, Submit, Query, pooled ? null : Register, token, cancel);

        private RegisteredWaitHandle Register(WaitHandle handle, WaitOrTimerCallback callback, object state)
        {
            Event = handle.SafeWaitHandle;
            if (FailRegistration) throw new InvalidOperationException("模拟注册失败。");
            return ThreadPool.UnsafeRegisterWaitForSingleObject(handle, callback, state, Timeout.Infinite, true);
        }

        internal bool Submit(nint handle, byte pipeId, byte* buffer, uint length, uint* count, NativeOverlapped* overlapped)
        {
            owner.CheckLive(); Check.Equal((nint)456, handle);
            Check.True(count == null && overlapped != null && buffer != null);
            SubmitCalls++;
            SubmitLength = length;
            SubmittedAddress = (nint)overlapped;
            SubmitPipeId = pipeId;
            _buffer = buffer;
            Memory.NativeSubmissionStarted = true;
            _eventHandle = overlapped->EventHandle & ~((nint)1);
            if (ThrowSubmit) throw new InvalidOperationException("模拟投递入口异常。");
            BeforeSubmitReturn?.Invoke();
            if (owner.SystemIo) return CompletedInline = PipeIo.ReadFile(owner.File, buffer, length, null, overlapped);
            Marshal.SetLastPInvokeError(Immediate ? 5 : SubmitError);
            return Immediate;
        }

        internal bool Query(nint handle, NativeOverlapped* overlapped, out uint count)
        {
            owner.CheckLive(); Check.Equal((nint)456, handle);
            Check.Equal(0, Memory.UnpinCalls);
            BeforeQueryReturn?.Invoke();
            if (owner.SystemIo)
            {
                bool success = PipeIo.GetOverlappedResult(owner.File, overlapped, out count, false);
                if (!success && AfterIncompleteQuery is not null)
                {
                    int lastError = Marshal.GetLastPInvokeError();
                    if (lastError == NativeConstants.ERROR_IO_INCOMPLETE) AfterIncompleteQuery();
                    Marshal.SetLastPInvokeError(lastError);
                }
                return success;
            }
            count = Math.Min(3u, SubmitLength);
            int error = Volatile.Read(ref CompletionError);
            if (error == 0)
                OnSuccessfulQuery?.Invoke(_buffer, count);
            Marshal.SetLastPInvokeError(error == 0 ? 5 : error);
            return error == 0;
        }

        internal void Complete(int error = 0)
        {
            // 原生终态只通知一次；外层 Task 可能晚于事件释放才标为完成。
            if (Interlocked.Exchange(ref _completionSent, 1) != 0) return;
            Volatile.Write(ref CompletionError, error);
            Check.True(Kernel32Native.SetEvent(_eventHandle));
        }
        internal bool WaitForEventRelease() => Event is null || SpinWait.SpinUntil(() => Event.IsClosed, TimeSpan.FromSeconds(5));
        internal int Result() => Task!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
    }

    private sealed class CountingMemory(FakeDevice owner) : MemoryManager<byte>
    {
        private readonly byte[] _data = new byte[16];
        private GCHandle _pin;
        internal int PinCalls, UnpinCalls;
        internal bool ThrowPin, NativeSubmissionStarted;
        internal Action? BeforePin, BeforeUnpin;
        internal bool IsPinned => _pin.IsAllocated;
        public override Span<byte> GetSpan() => _data;
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            BeforePin?.Invoke();
            if (ThrowPin) throw new InvalidOperationException("模拟固定内存失败。");
            PinCalls++;
            _pin = GCHandle.Alloc(_data, GCHandleType.Pinned);
            return new MemoryHandle((byte*)_pin.AddrOfPinnedObject() + elementIndex, default, this);
        }
        public override void Unpin()
        {
            BeforeUnpin?.Invoke();
            if (NativeSubmissionStarted)
                owner.CheckLive();
            _pin.Free();
            UnpinCalls++;
        }
        protected override void Dispose(bool disposing) => Check.True(!_pin.IsAllocated);
    }

    private sealed class RejectingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
            => throw new InvalidOperationException("关闭不应请求调用方上下文。");
    }

    private static class PipeIo
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WriteFile(SafeFileHandle handle, byte* buffer, uint length,
            uint* count, NativeOverlapped* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadFile(SafeFileHandle handle, byte* buffer, uint length,
            uint* count, NativeOverlapped* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(SafeFileHandle handle, NativeOverlapped* overlapped,
            out uint count, [MarshalAs(UnmanagedType.Bool)] bool wait);
    }
}
