using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Benchmarks;

internal static unsafe class PipeTransferTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Policies: UCHAR 策略方向、宽度和 SDK 编号", BooleanPolicies),
        ("Policies: 原生错误和错误宽度", BooleanPolicyErrors),
        ("Policies: RAW_IO 提交前验证包长、上限和策略变化", RawReads),
        ("PipeSize: 在 Bulk/Interrupt IN 和 OUT 上读回驱动的 ULONG 字节数", MaximumTransferSize),
        ("PipeSize: 读取失败保留原生错误，成功须返回完整 ULONG", MaximumTransferSizeErrors),
        ("PipeSize: 在查询策略前校验会话、端点类型和激活设置", MaximumTransferSizeValidation),
        ("PipeTimeout: 两类管道的 IN/OUT 使用 4 字节毫秒数并读回驱动值", TimeoutValues),
        ("PipeTimeout: 拒绝原生成功但返回长度异常的值", TimeoutLength),
        ("PipeTimeout: 保留策略原生错误及管道地址", TimeoutErrors),
        ("PipeTimeout: 校验端点、会话与当前设置后才访问策略", TimeoutValidation),
        ("Pipes: Bulk/Interrupt IN 保留数据和实际长度", Receive),
        ("Pipes: Bulk/Interrupt OUT 接受只读发送区", Send),
        ("Pipes: 读写只访问切片范围", Slices),
        ("Pipes: 支持超过 4096 且不按包长取整的缓冲区", LargeBuffer),
        ("Pipes: 同步并发请求独占事件，复用前清除完成信号", SyncEventReuse),
        ("同步 worker: 首次读在中止后不得进入原生提交", () => WorkerStopBeforeAdmission(retry: false)),
        ("同步 worker: 超时重试在中止后不得进入原生提交", () => WorkerStopBeforeAdmission(retry: true)),
        ("同步 worker: 在途写收到中止并按原令牌收尾", WorkerStopAfterAdmission),
        ("Pipes: 空读取校验端点后不提交读请求", EmptyRead),
        ("Pipes: 空写入仍提交原生零长度请求", EmptyWrite),
        ("Pipes: 成功零字节读取忽略残留错误码", ZeroRead),
        ("Pipes: 写入返回实际长度且不自动补发", ShortWrite),
        ("Pipes: 拒绝空端点引用", NullEndpoint),
        ("Pipes: 读写方向不匹配时拒绝进入 native", WrongDirection),
        ("Pipes: Control/Isochronous 使用专门传输入口", WrongType),
        ("Pipes: 拒绝端点零和地址保留位", InvalidAddress),
        ("Pipes: 拒绝其他会话及重新打开前的端点", WrongSession),
        ("Pipes: 校验当前设置值而非枚举索引", CurrentSetting),
        ("Pipes: 设置查询失败保留错误且不提交传输", SettingFailure),
        ("Pipes: 读写失败保留操作、端点和错误码", NativeFailure),
        ("Pipes: 拒绝超过容量的完成长度", InvalidCount),
        ("Pipes: 关闭后读写在进入 native 前被拒绝", Disposed),
        ("Pipes: 保留端点快照不阻止设备终结", EndpointLifetime),
        ("Pipes: Dispose 等待成功读取结束", () => DisposeDuringCall(read: true, fail: false)),
        ("Pipes: Dispose 等待成功写入结束", () => DisposeDuringCall(read: false, fail: false)),
        ("Pipes: 读取失败返回后才释放句柄", () => DisposeDuringCall(read: true, fail: true)),
        ("Pipes: 写入失败返回后才释放句柄", () => DisposeDuringCall(read: false, fail: true)),
        ("Pipes: Dispose 也等待当前设置查询结束", () => DisposeDuringCall(read: true, fail: false, duringSetting: true)),
    ];

    private static void WorkerStopBeforeAdmission(bool retry)
    {
        using var fake = new FakeTransfer();
        using var stop = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int attempts = 0, submitted = 0, aborts = 0;
        using var worker = new CanPipeWorkers.Pipe(0x81, (buffer, token) =>
        {
            if (++attempts > (retry ? 1 : 0))
            {
                entered.Set(); // 工作线程已检查令牌，尚未取得设备接纳锁。
                resume.Wait(deadline.Token);
            }
            return fake.Device.TransferPipeSync(fake.Input, buffer.Span, true, fake.GetCurrent,
                (_, _, _, _, _, _) =>
                {
                    submitted++;
                    Marshal.SetLastPInvokeError(121);
                    return false;
                }, (nint _, NativeOverlapped* _, out uint _) => throw new InvalidOperationException("提交失败后不应查询结果。"), token);
        }, () => { });
        worker.Submit(new byte[8], stop.Token);
        try
        {
            entered.Wait(deadline.Token);
            stop.Cancel();
            fake.Device.MaintainPipeCore(fake.Input, false, false, fake.GetCurrent,
                (_, _) => { aborts++; return true; }, (_, _) => true, (_, _) => true).WaitAsync(deadline.Token).GetAwaiter().GetResult();
        }
        finally { resume.Set(); }
        Check.Equal(stop.Token, Check.Throws<OperationCanceledException>(() => worker.Result(deadline.Token)).CancellationToken);
        Check.Equal(retry ? 1 : 0, submitted);
        Check.Equal(0, aborts);
    }

    private static void WorkerStopAfterAdmission()
    {
        using var fake = new FakeTransfer();
        using var stop = new CancellationTokenSource();
        using var pending = new ManualResetEventSlim();
        using var nativeAborted = new ManualResetEventSlim();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int submitted = 0, aborts = 0;
        using var worker = new CanPipeWorkers.Pipe(0x02, (buffer, token) =>
            fake.Device.TransferPipeSync(fake.Output, buffer.Span, false, fake.GetCurrent,
                (_, _, _, _, _, _) => { submitted++; Marshal.SetLastPInvokeError(997); return false; },
                (nint _, NativeOverlapped* _, out uint count) =>
                {
                    pending.Set();
                    nativeAborted.Wait(deadline.Token);
                    count = 0;
                    Marshal.SetLastPInvokeError(995);
                    return false;
                }, token), () => { });
        worker.Submit(new byte[8], stop.Token);
        try
        {
            pending.Wait(deadline.Token);
            stop.Cancel();
            fake.Device.MaintainPipeCore(fake.Output, false, false, fake.GetCurrent,
                (_, _) => { aborts++; nativeAborted.Set(); return true; }, (_, _) => true, (_, _) => true)
                .WaitAsync(deadline.Token).GetAwaiter().GetResult();
        }
        finally { nativeAborted.Set(); }
        Check.Equal(stop.Token, Check.Throws<OperationCanceledException>(() => worker.Result(deadline.Token)).CancellationToken);
        Check.Equal(1, submitted);
        Check.Equal(1, aborts);
    }

    private static void BooleanPolicies()
    {
        foreach (var type in new[] { UsbPipeType.Bulk, UsbPipeType.Interrupt })
        {
            using var fake = new FakeTransfer(type);
            foreach (var (policy, id, input, output) in new[]
            {
                (UsbBooleanPipePolicy.ShortPacketTerminate, 1u, false, true),
                (UsbBooleanPipePolicy.AutoClearStall, 2u, true, false),
                (UsbBooleanPipePolicy.IgnoreShortPackets, 4u, true, false),
                (UsbBooleanPipePolicy.AllowPartialReads, 5u, true, false),
                (UsbBooleanPipePolicy.AutoFlush, 6u, true, false),
                (UsbBooleanPipePolicy.RawIo, 7u, true, false),
                (UsbBooleanPipePolicy.ResetPipeOnResume, 9u, true, true)
            })
            foreach (var endpoint in new[] { fake.Input, fake.Output })
            {
                if (!(endpoint.IsIn ? input : output))
                {
                    Check.Throws<ArgumentException>(() => fake.Device.GetPipePolicy(endpoint, policy));
                    Check.Throws<ArgumentException>(() => fake.Device.SetPipePolicy(endpoint, policy, true));
                    continue;
                }
                byte stored = 0;
                foreach (bool enabled in new[] { true, false })
                {
                    fake.Device.SetBooleanPolicyCore(endpoint, policy, enabled, fake.GetCurrent, (h, pipe, key, size, value) =>
                    {
                        Check.Equal((nint)456, h); Check.Equal(endpoint.PipeId, pipe);
                        Check.Equal(id, key); Check.Equal(1u, size);
                        Check.Equal(enabled ? (byte)1 : (byte)0, *(byte*)value);
                        stored = enabled ? (byte)255 : (byte)0;
                        return true;
                    });
                    bool actual = fake.Device.GetBooleanPolicyCore(endpoint, policy, fake.GetCurrent,
                        (nint h, byte pipe, uint key, ref uint size, void* value) =>
                        {
                            Check.Equal(id, key); Check.Equal(1u, size); Check.Equal(endpoint.PipeId, pipe);
                            *(byte*)value = stored;
                            return true;
                        });
                    Check.Equal(enabled, actual);
                }
            }
        }
    }

    private static void BooleanPolicyErrors()
    {
        using var fake = new FakeTransfer();
        var policy = UsbBooleanPipePolicy.AutoFlush;
        Check.Throws<ArgumentOutOfRangeException>(() => fake.Device.GetPipePolicy(fake.Input, (UsbBooleanPipePolicy)3));
        var error = Check.Throws<UsbException>(() => fake.Device.SetBooleanPolicyCore(fake.Input, policy, true,
            fake.GetCurrent, (_, _, _, _, _) => { Marshal.SetLastPInvokeError(87); return false; }));
        Check.Equal(87, error.NativeErrorCode); Check.Equal((byte?)fake.Input.PipeId, error.PipeId);
        Check.Throws<InvalidDataException>(() => fake.Device.GetBooleanPolicyCore(fake.Input, policy, fake.GetCurrent,
            (nint h, byte pipe, uint key, ref uint size, void* value) => { size = 4; return true; }));
    }

    private static void RawReads()
    {
        bool raw = false;
        int probes = 0;
        bool Get(nint h, byte pipe, uint key, ref uint size, void* value)
        {
            probes++;
            if (key == 7) *(byte*)value = raw ? (byte)1 : (byte)0;
            else { Check.Equal(8u, key); *(uint*)value = 1024u; }
            return true;
        }
        using var fake = new FakeTransfer(getReadPolicy: Get);
        bool Set(nint h, byte pipe, uint key, uint size, void* value) { raw = *(byte*)value != 0; return true; }
        Check.Equal(3, fake.Read(new byte[7]));
        fake.Device.SetBooleanPolicyCore(fake.Input, UsbBooleanPipePolicy.RawIo, true, fake.GetCurrent, Set);
        Check.Throws<ArgumentOutOfRangeException>(() => fake.Read(new byte[513]));
        Check.Throws<ArgumentOutOfRangeException>(() => fake.Read(new byte[1536]));
        Check.Throws<ArgumentOutOfRangeException>(() => fake.Device.TransferAsyncCore(fake.Input, new byte[5], true,
            fake.GetCurrent, (_, _, _, _, _, _) => throw new Exception(),
            (nint h, NativeOverlapped* ov, out uint count) => throw new Exception()));
        Check.Equal(1, fake.TransferCalls);
        Check.Equal(3, fake.Read(new byte[1024]));
        Check.Equal(3, probes);
        fake.Device.SetBooleanPolicyCore(fake.Input, UsbBooleanPipePolicy.RawIo, false, fake.GetCurrent, Set);
        Check.Equal(3, fake.Read(new byte[7]));
    }

    private static void MaximumTransferSize()
    {
        foreach (var type in new[] { UsbPipeType.Bulk, UsbPipeType.Interrupt })
        {
            using var fake = new FakeTransfer(type);
            foreach (var endpoint in new[] { fake.Input, fake.Output })
            {
                uint reported = 65536;
                bool Get(nint handle, byte pipeId, uint policy, ref uint length, void* value)
                {
                    Check.Equal((nint)456, handle);
                    Check.Equal(endpoint.PipeId, pipeId);
                    Check.Equal(8u, policy);
                    Check.Equal(4u, length);
                    *(uint*)value = reported;
                    return true;
                }

                Check.Equal(65536u, fake.Device.GetMaximumTransferSizeCore(endpoint, fake.GetCurrent, Get));
                reported = uint.MaxValue;
                Check.Equal(uint.MaxValue, fake.Device.GetMaximumTransferSizeCore(endpoint, fake.GetCurrent, Get));
            }
        }
    }

    private static void MaximumTransferSizeErrors()
    {
        using var fake = new FakeTransfer();
        bool success = false;
        uint reportedLength = 0;
        bool Get(nint handle, byte pipeId, uint policy, ref uint length, void* value)
        {
            length = reportedLength;
            Marshal.SetLastPInvokeError(122);
            return success;
        }
        uint Read() => fake.Device.GetMaximumTransferSizeCore(fake.Output, fake.GetCurrent, Get);
        var error = Check.Throws<UsbException>(() => Read());
        Check.Equal("WinUsb_GetPipePolicy", error.Operation);
        Check.Equal(122, error.NativeErrorCode);
        Check.Equal((byte?)fake.Output.PipeId, error.PipeId);

        success = true;
        foreach (uint invalid in new[] { 0u, 1u, 8u })
        {
            reportedLength = invalid;
            Check.Throws<InvalidDataException>(() => Read());
        }
    }

    private static void MaximumTransferSizeValidation()
    {
        using var fake = new FakeTransfer();
        using var other = new FakeTransfer();
        using var iso = new FakeTransfer(UsbPipeType.Isochronous);
        Check.Throws<ArgumentNullException>(() => fake.Device.GetMaximumTransferSizeBytes(null!));
        Check.Throws<ArgumentException>(() => fake.Device.GetMaximumTransferSizeBytes(other.Input));
        Check.Throws<NotSupportedException>(() => iso.Device.GetMaximumTransferSizeBytes(iso.Output));
        fake.ActiveSetting = 2;
        Check.Throws<InvalidOperationException>(() => fake.Device.GetMaximumTransferSizeCore(fake.Input,
            fake.GetCurrent, (nint h, byte pipe, uint policy, ref uint length, void* value) =>
                throw new Exception("未激活的端点不应进入策略查询。")));
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Device.GetMaximumTransferSizeBytes(fake.Input));
    }

    private static void TimeoutValues()
    {
        foreach (var type in new[] { UsbPipeType.Bulk, UsbPipeType.Interrupt })
        {
            using var fake = new FakeTransfer(type);
            foreach (UsbEndpoint endpoint in new[] { fake.Input, fake.Output })
            {
                uint expected = 0;
                bool Set(nint handle, byte pipeId, uint policy, uint length, void* value)
                {
                    Check.Equal((nint)456, handle);
                    Check.Equal(endpoint.PipeId, pipeId);
                    Check.Equal(3u, policy); // Windows SDK 中 PIPE_TRANSFER_TIMEOUT 的值。
                    Check.Equal(4u, length);
                    Check.Equal(expected, *(uint*)value);
                    return true;
                }
                bool Get(nint handle, byte pipeId, uint policy, ref uint length, void* value)
                {
                    Check.Equal((nint)456, handle);
                    Check.Equal(endpoint.PipeId, pipeId);
                    Check.Equal(3u, policy);
                    Check.Equal(4u, length);
                    *(uint*)value = expected;
                    return true;
                }
                foreach (uint milliseconds in new[] { 0u, 1500u, uint.MaxValue })
                {
                    expected = milliseconds;
                    fake.Device.SetPipeTimeoutCore(endpoint, milliseconds, fake.GetCurrent, Set);
                    Check.Equal(expected, fake.Device.GetPipeTimeoutCore(endpoint, fake.GetCurrent, Get));
                }
                // 驱动返回不同的值时，Get 必须重新读取。
                expected = 17;
                Check.Equal(expected, fake.Device.GetPipeTimeoutCore(endpoint, fake.GetCurrent, Get));
            }
        }
    }

    private static void TimeoutLength()
    {
        using var fake = new FakeTransfer();
        foreach (uint invalid in new[] { 0u, 2u, 8u, uint.MaxValue })
        {
            bool Get(nint handle, byte pipeId, uint policy, ref uint length, void* value)
            {
                length = invalid;
                return true;
            }
            Check.Throws<InvalidDataException>(() => fake.Device.GetPipeTimeoutCore(fake.Input, fake.GetCurrent, Get));
        }
    }

    private static void TimeoutErrors()
    {
        using var fake = new FakeTransfer();
        static bool Get(nint handle, byte pipeId, uint policy, ref uint length, void* value)
        {
            length = 0;
            Marshal.SetLastPInvokeError(122);
            return false;
        }
        static bool Set(nint handle, byte pipeId, uint policy, uint length, void* value)
        {
            Marshal.SetLastPInvokeError(87);
            return false;
        }
        var read = Check.Throws<UsbException>(() => fake.Device.GetPipeTimeoutCore(fake.Input, fake.GetCurrent, Get));
        Check.Equal("WinUsb_GetPipePolicy", read.Operation);
        Check.Equal(122, read.NativeErrorCode);
        Check.Equal((byte?)fake.Input.PipeId, read.PipeId);
        var write = Check.Throws<UsbException>(() => fake.Device.SetPipeTimeoutCore(fake.Output, 500, fake.GetCurrent, Set));
        Check.Equal("WinUsb_SetPipePolicy", write.Operation);
        Check.Equal(87, write.NativeErrorCode);
        Check.Equal((byte?)fake.Output.PipeId, write.PipeId);
    }

    private static void TimeoutValidation()
    {
        using var fake = new FakeTransfer();
        using var other = new FakeTransfer();
        Check.Throws<ArgumentNullException>(() => fake.Device.GetPipeTimeoutMilliseconds(null!));
        Check.Throws<ArgumentException>(() => fake.Device.SetPipeTimeoutMilliseconds(other.Input, 100));
        using var iso = new FakeTransfer(UsbPipeType.Isochronous);
        Check.Throws<NotSupportedException>(() => iso.Device.GetPipeTimeoutMilliseconds(iso.Output));

        fake.ActiveSetting = 2; // 接口处于其他设置，拒绝进入策略调用。
        Check.Throws<InvalidOperationException>(() => fake.Device.SetPipeTimeoutCore(fake.Input, 0, fake.GetCurrent,
            (_, _, _, _, _) => throw new Exception("不应设置未激活管道的策略。")));
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Device.GetPipeTimeoutMilliseconds(fake.Input));
        Check.Throws<ObjectDisposedException>(() => fake.Device.SetPipeTimeoutMilliseconds(fake.Output, 100));
    }

    private static void Receive()
    {
        Span<byte> buffer = stackalloc byte[16];
        foreach (var type in new[] { UsbPipeType.Bulk, UsbPipeType.Interrupt })
        {
            using var fake = new FakeTransfer(type);
            buffer.Fill(0xcc);
            int actual = fake.Read(buffer);
            Check.Equal(3, actual);
            Check.True(buffer[..actual].SequenceEqual(fake.Data));
            Check.True(buffer[actual..].IndexOfAnyExcept((byte)0xcc) < 0);
            Check.Equal((uint)16, fake.BufferLength);
            Check.Equal(1, fake.SettingCalls);
            Check.Equal(1, fake.TransferCalls);
        }
    }

    private static void Send()
    {
        foreach (var type in new[] { UsbPipeType.Bulk, UsbPipeType.Interrupt })
        {
            using var fake = new FakeTransfer(type);
            ReadOnlySpan<byte> buffer = [0x10, 0x20, 0x30];
            Check.Equal(buffer.Length, fake.Write(buffer));
            Check.True(buffer.SequenceEqual(fake.Data));
            Check.Equal(1, fake.TransferCalls);
        }
    }

    private static void Slices()
    {
        using var fake = new FakeTransfer();
        byte[] buffer = Enumerable.Repeat((byte)0xcc, 12).ToArray();
        Check.Equal(3, fake.Read(buffer.AsSpan(4, 3)));
        Check.True(buffer.AsSpan(0, 4).IndexOfAnyExcept((byte)0xcc) < 0);
        Check.True(buffer.AsSpan(4, 3).SequenceEqual(fake.Data));
        Check.True(buffer.AsSpan(7).IndexOfAnyExcept((byte)0xcc) < 0);
        Check.Equal(3, fake.Write(buffer.AsSpan(4, 3)));
        Check.Equal((uint)3, fake.BufferLength);
    }

    private static void LargeBuffer()
    {
        using var fake = new FakeTransfer
        {
            Data = Enumerable.Range(0, 8193).Select(i => (byte)i).ToArray()
        };
        byte[] buffer = new byte[fake.Data.Length];
        Check.Equal(8193, fake.Read(buffer));
        Check.True(buffer.AsSpan().SequenceEqual(fake.Data));
        Check.Equal(8193, fake.Write(buffer));
        Check.Equal((uint)8193, fake.BufferLength);
        Check.Equal(2, fake.TransferCalls);
    }

    private static void SyncEventReuse()
    {
        using var fake = new FakeTransfer();
        using var waiting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        nint first = 0, second = 0;
        nint Run(bool hold)
        {
            nint observed = 0;
            fake.Device.ReadCore(fake.Input, new byte[1], fake.GetCurrent, (h, id, data, length, count, ov) =>
            {
                observed = ov->EventHandle & ~(nint)1;
                using var borrowed = new EventWaitHandle(false, EventResetMode.ManualReset);
                borrowed.SafeWaitHandle = new SafeWaitHandle(observed, ownsHandle: false);
                Check.True(!borrowed.WaitOne(0), "提交时保留了上笔完成信号。");
                borrowed.Set();
                return true;
            }, (nint handle, NativeOverlapped* ov, out uint count) =>
            {
                if (hold)
                {
                    first = observed;
                    waiting.Set();
                    Check.True(release.Wait(TimeSpan.FromSeconds(5)));
                }
                count = 0;
                return true;
            });
            return observed;
        }
        Task pending = Task.Run(() => Run(true));
        try
        {
            Check.True(waiting.Wait(TimeSpan.FromSeconds(5)));
            second = Run(false);
            Check.True(first != second);
            Check.Equal(second, Run(false));
        }
        finally { release.Set(); pending.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
    }

    private static void EmptyRead()
    {
        using var fake = new FakeTransfer();
        Check.Equal(0, fake.Read(Span<byte>.Empty));
        Check.Equal(1, fake.SettingCalls);
        Check.Equal(0, fake.TransferCalls);
        fake.ActiveSetting = 2;
        Check.Throws<InvalidOperationException>(() => fake.Read(Array.Empty<byte>()));
        Check.Equal(0, fake.TransferCalls);
    }

    private static void EmptyWrite()
    {
        using var fake = new FakeTransfer { Data = [] };
        Check.Equal(0, fake.Write(ReadOnlySpan<byte>.Empty));
        Check.Equal(0, fake.Write(new byte[4].AsSpan(2, 0)));
        Check.Equal((uint)0, fake.BufferLength);
        Check.Equal(2, fake.TransferCalls);
    }

    private static void ZeroRead()
    {
        using var fake = new FakeTransfer { Data = [] };
        Check.Equal(0, fake.Read(new byte[16]));
        Check.Equal(1, fake.TransferCalls);
    }

    private static void ShortWrite()
    {
        foreach (uint actual in new uint[] { 0, 2 })
        {
            using var fake = new FakeTransfer { ReportedCount = actual };
            Check.Equal((int)actual, fake.Write(fake.Data));
            Check.Equal(1, fake.TransferCalls);
        }
    }

    private static void NullEndpoint()
    {
        using var fake = new FakeTransfer();
        Check.Throws<ArgumentNullException>(() => fake.ReadFrom(null!, new byte[16]));
        Check.Throws<ArgumentNullException>(() => fake.WriteTo(null!, fake.Data));
        Check.Equal(0, fake.SettingCalls);
        Check.Equal(0, fake.TransferCalls);
    }

    private static void WrongDirection()
    {
        using var fake = new FakeTransfer();
        Check.Throws<ArgumentException>(() => fake.ReadFrom(fake.Output, new byte[16]));
        Check.Throws<ArgumentException>(() => fake.WriteTo(fake.Input, fake.Data));
        Check.Equal(0, fake.SettingCalls);
        Check.Equal(0, fake.TransferCalls);
    }

    private static void WrongType()
    {
        foreach (var type in new[] { UsbPipeType.Control, UsbPipeType.Isochronous })
        {
            using var fake = new FakeTransfer(type);
            Check.Throws<NotSupportedException>(() => fake.Read(new byte[16]));
            Check.Throws<NotSupportedException>(() => fake.Write(fake.Data));
            Check.Equal(0, fake.SettingCalls);
            Check.Equal(0, fake.TransferCalls);
        }
    }

    private static void InvalidAddress()
    {
        foreach ((byte input, byte output) in new[] { ((byte)0x80, (byte)0), ((byte)0x91, (byte)0x12) })
        {
            using var fake = new FakeTransfer(inputId: input, outputId: output);
            Check.Throws<ArgumentException>(() => fake.Read(new byte[16]));
            Check.Throws<ArgumentException>(() => fake.Write(fake.Data));
            Check.Equal(0, fake.SettingCalls);
            Check.Equal(0, fake.TransferCalls);
        }
    }

    private static void WrongSession()
    {
        using var first = new FakeTransfer();
        using var second = new FakeTransfer(); // 路径和伪原生句柄相同，仍是不同打开会话。
        foreach (bool closeFirst in new[] { false, true })
        {
            if (closeFirst) first.Device.Dispose();
            Check.Throws<ArgumentException>(() => second.ReadFrom(first.Input, new byte[16]));
            Check.Throws<ArgumentException>(() => second.WriteTo(first.Output, second.Data));
        }
        Check.Equal(0, second.SettingCalls);
        Check.Equal(0, second.TransferCalls);
    }

    private static void CurrentSetting()
    {
        using var fake = new FakeTransfer();
        Check.Equal((byte)2, fake.Input.AlternateSettingIndex);
        Check.Equal((byte)7, fake.Input.AlternateSetting);
        Check.Equal(3, fake.Read(new byte[16]));
        fake.ActiveSetting = 2;
        Check.Throws<InvalidOperationException>(() => fake.Read(new byte[16]));
        Check.Throws<InvalidOperationException>(() => fake.Write(fake.Data));
        Check.Equal(1, fake.TransferCalls);
        fake.ActiveSetting = 7;
        Check.Equal(3, fake.Write(fake.Data));
    }

    private static void SettingFailure()
    {
        using var fake = new FakeTransfer { SettingError = 31, ActiveSetting = 99 };
        var readError = Check.Throws<UsbException>(() => fake.Read(new byte[16]));
        var writeError = Check.Throws<UsbException>(() => fake.Write(fake.Data));
        foreach (var error in new[] { readError, writeError })
        {
            Check.Equal("WinUsb_GetCurrentAlternateSetting", error.Operation);
            Check.Equal(31, error.NativeErrorCode);
        }
        Check.Equal((byte?)0x81, readError.PipeId);
        Check.Equal((byte?)0x02, writeError.PipeId);
        Check.Equal(0, fake.TransferCalls);
    }

    private static void NativeFailure()
    {
        foreach (int code in new[] { 5, 995, 121 })
        {
            using var fake = new FakeTransfer { Error = code, ReportedCount = uint.MaxValue };
            var readError = Check.Throws<UsbException>(() => fake.Read(new byte[16]));
            var writeError = Check.Throws<UsbException>(() => fake.Write(fake.Data));
            Check.Equal("WinUsb_ReadPipe", readError.Operation);
            Check.Equal("WinUsb_WritePipe", writeError.Operation);
            Check.Equal((byte?)0x81, readError.PipeId);
            Check.Equal((byte?)0x02, writeError.PipeId);
            foreach (var error in new[] { readError, writeError })
            {
                Check.Equal(code, error.NativeErrorCode);
                Check.Equal(code, ((System.ComponentModel.Win32Exception)error.InnerException!).NativeErrorCode);
            }
            Check.True(!fake.File.IsClosed && !fake.Device.IsDisposed);
            fake.Error = null;
            fake.ReportedCount = null;
            Check.Equal(3, fake.Read(new byte[16]));
            Check.Equal(3, fake.Write(fake.Data));
        }
    }

    private static void InvalidCount()
    {
        foreach (uint count in new uint[] { 4, uint.MaxValue })
        {
            using var fake = new FakeTransfer { ReportedCount = count };
            Check.Throws<InvalidDataException>(() => fake.Read(new byte[3]));
            Check.Throws<InvalidDataException>(() => fake.Write(fake.Data));
        }
        using var empty = new FakeTransfer { Data = [], ReportedCount = 1 };
        Check.Throws<InvalidDataException>(() => empty.Write(Array.Empty<byte>()));
    }

    private static void Disposed()
    {
        using var fake = new FakeTransfer();
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Read(Array.Empty<byte>()));
        Check.Throws<ObjectDisposedException>(() => fake.Write(Array.Empty<byte>()));
        Check.Throws<ObjectDisposedException>(() => fake.Device.Read(fake.Input, new byte[16]));
        Check.Throws<ObjectDisposedException>(() => fake.Device.Write(fake.Output, fake.Data));
        Check.Equal(0, fake.SettingCalls);
        Check.Equal(0, fake.TransferCalls);
    }

    private static void EndpointLifetime()
    {
        var snapshot = CreateUnrootedDevice();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check.True(!snapshot.Device.IsAlive, "端点快照使设备对象仍然存活。");
        Check.True(snapshot.File.IsClosed);
        Check.Equal((byte)0x81, snapshot.Endpoint.PipeId);
        GC.KeepAlive(snapshot.Endpoint);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (UsbEndpoint Endpoint, SafeFileHandle File, WeakReference Device) CreateUnrootedDevice()
    {
        var fake = new FakeTransfer();
        return (fake.Input, fake.File, new WeakReference(fake.Device));
    }

    private static void DisposeDuringCall(bool read, bool fail, bool duringSetting = false)
    {
        using var fake = new FakeTransfer { Error = fail ? 5 : null };
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var disposeStarted = new ManualResetEventSlim();
        Action block = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)), "测试未放行管道操作。");
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0, "调用期间句柄已释放。");
        };
        if (duringSetting) fake.BeforeSetting = block;
        else fake.BeforeTransfer = block;

        Task transfer = Task.Run(() =>
        {
            int Run() => read ? fake.Read(new byte[16]) : fake.Write(fake.Data);
            if (fail) Check.Equal(5, Check.Throws<UsbException>(() => Run()).NativeErrorCode);
            else Check.Equal(3, Run());
        });
        Task? dispose = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            dispose = Task.Factory.StartNew(() =>
            {
                disposeStarted.Set();
                fake.Device.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!dispose.Wait(TimeSpan.FromMilliseconds(100)), "管道操作结束前 Dispose 已返回。");
        }
        finally
        {
            resume.Set();
            try { transfer.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            finally { dispose?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        }
        Check.True(fake.File.IsClosed && fake.Device.IsDisposed);
        Check.Equal(1, fake.FreeCalls);
        Check.Equal(1, fake.TransferCalls);
    }

    internal sealed class FakeTransfer : IDisposable
    {
        internal readonly SafeFileHandle File = new(123, ownsHandle: false);
        internal readonly UsbDevice Device;
        internal readonly UsbEndpoint Input, Output;
        internal byte ActiveSetting = 7;
        internal byte[] Data = [0x10, 0x20, 0x30];
        internal uint BufferLength;
        internal uint? ReportedCount;
        internal int? Error, SettingError;
        internal int SettingCalls, TransferCalls, FreeCalls;
        internal Action? BeforeSetting, BeforeTransfer;

        internal FakeTransfer(UsbPipeType type = UsbPipeType.Bulk, byte inputId = 0x81, byte outputId = 0x02,
            UsbDevice.GetPipePolicyNative? getReadPolicy = null)
        {
            Device = UsbDevice.OpenCore("pipe-test", _ => File,
                (SafeFileHandle file, out nint handle) => { handle = 456; return true; },
                _ => { Interlocked.Increment(ref FreeCalls); return true; }, cancelIo: _ => true, getReadPolicy: getReadPolicy ?? Check.RawIoDisabled);
            var endpoints = Device.QueryEndpointsCore(2,
                (nint handle, byte index, out UsbInterfaceDescriptor descriptor) =>
                {
                    Check.Equal((byte)2, index);
                    descriptor = new() { InterfaceNumber = 3, AlternateSetting = 7, NumEndpoints = 2 };
                    return true;
                },
                (nint handle, byte settingIndex, byte pipeIndex, out WinUsbPipeInformation pipe) =>
                {
                    pipe = new()
                    {
                        PipeType = type, PipeId = pipeIndex == 0 ? inputId : outputId, MaximumPacketSize = 512
                    };
                    return true;
                });
            Input = endpoints[0];
            Output = endpoints[1];
        }

        internal int Read(Span<byte> buffer) => ReadFrom(Input, buffer);
        internal int Write(ReadOnlySpan<byte> buffer) => WriteTo(Output, buffer);
        internal int ReadFrom(UsbEndpoint endpoint, Span<byte> buffer) =>
            Device.ReadCore(endpoint, buffer, GetCurrent, TransferNative, GetResult);
        internal int WriteTo(UsbEndpoint endpoint, ReadOnlySpan<byte> buffer) =>
            Device.WriteCore(endpoint, buffer, GetCurrent, TransferNative, GetResult);

        internal bool GetCurrent(nint handle, out byte setting)
        {
            Check.Equal((nint)456, handle);
            Check.True(!File.IsClosed);
            SettingCalls++;
            BeforeSetting?.Invoke();
            setting = ActiveSetting;
            Marshal.SetLastPInvokeError(SettingError ?? 5);
            return SettingError is null;
        }

        private bool TransferNative(nint handle, byte pipeId, byte* buffer, uint length,
            uint* transferred, NativeOverlapped* overlapped)
        {
            Check.Equal((nint)456, handle);
            Check.True(!File.IsClosed && buffer != null && transferred == null && overlapped != null && overlapped->EventHandle != 0);
            Check.True(pipeId == Input.PipeId || pipeId == Output.PipeId);
            TransferCalls++;
            BufferLength = length;
            BeforeTransfer?.Invoke();
            if (Error is null)
            {
                var span = new Span<byte>(buffer, checked((int)length));
                if ((pipeId & 0x80) != 0) Data.AsSpan().CopyTo(span);
                else Check.True(span.SequenceEqual(Data));
            }
            Marshal.SetLastPInvokeError(Error ?? 5);
            return Error is null;
        }

        private bool GetResult(nint handle, NativeOverlapped* overlapped, out uint count)
        {
            Check.Equal((nint)456, handle);
            count = ReportedCount ?? (uint)Data.Length;
            return true;
        }

        public void Dispose() => Device.Dispose();
    }
}
