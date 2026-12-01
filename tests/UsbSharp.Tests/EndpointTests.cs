using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static class EndpointTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Endpoints: 地址、方向、类型和包长来自原生结果", Metadata),
        ("Endpoints: 零端点设置返回空集合", Empty),
        ("Endpoints: 映射四种原生传输类型", TransferTypes),
        ("Endpoints: 区分设置索引和 bAlternateSetting 值", AlternateSetting),
        ("Endpoints: 接口查询失败保留原生错误", InterfaceFailure),
        ("Endpoints: 中途管道查询失败不返回部分结果", PipeFailure),
        ("Endpoints: 返回只读快照且设备关闭后仍可读取", Snapshot),
        ("Endpoints: 关闭后查询在进入 native 前被拒绝", Disposed),
        ("Endpoints: Dispose 等待正在执行的查询结束", DisposeDuringQuery),
        ("Endpoints: 未知原生管道类型被拒绝", UnknownType),
    ];

    private static void Metadata()
    {
        using var fake = new FakeQuery();
        var endpoints = fake.Query();
        Check.Equal(2, endpoints.Count);
        Check.Equal((byte)0x81, endpoints[0].PipeId);
        Check.Equal((byte)1, endpoints[0].Number);
        Check.True(endpoints[0].IsIn && !endpoints[0].IsOut);
        Check.Equal(UsbTransferType.Bulk, endpoints[0].TransferType);
        Check.Equal((ushort)512, endpoints[0].MaximumPacketSize);
        Check.Equal((byte)3, endpoints[0].InterfaceNumber);
        Check.Equal((byte)0x02, endpoints[1].PipeId);
        Check.True(endpoints[1].IsOut && !endpoints[1].IsIn);
        Check.Equal(UsbTransferType.Interrupt, endpoints[1].TransferType);
        Check.Equal((byte)4, endpoints[1].Interval);
        Check.True(fake.Indices.SequenceEqual(new byte[] { 0, 1 }));
    }

    private static void Empty()
    {
        using var fake = new FakeQuery { Pipes = [] };
        Check.Equal(0, fake.Query().Count);
        Check.Equal(1, fake.InterfaceCalls);
        Check.Equal(0, fake.Indices.Count);
    }

    private static void TransferTypes()
    {
        (UsbPipeType Native, UsbTransferType Public)[] types =
        [
            (UsbPipeType.Control, UsbTransferType.Control),
            (UsbPipeType.Isochronous, UsbTransferType.Isochronous),
            (UsbPipeType.Bulk, UsbTransferType.Bulk),
            (UsbPipeType.Interrupt, UsbTransferType.Interrupt),
        ];
        foreach (var type in types)
        {
            using var fake = new FakeQuery();
            fake.Pipes[0].PipeType = type.Native;
            Check.Equal(type.Public, fake.Query()[0].TransferType);
        }
    }

    private static void AlternateSetting()
    {
        using var fake = new FakeQuery { ExpectedSettingIndex = 2, SettingValue = 7 };
        var endpoints = fake.Query();
        Check.Equal((byte)2, endpoints[0].AlternateSettingIndex);
        Check.Equal((byte)7, endpoints[0].AlternateSetting);
        Check.True(endpoints.All(endpoint => endpoint.InterfaceNumber == 3));
    }

    private static void InterfaceFailure()
    {
        foreach (int code in new[] { 5, 259 })
        {
            using var fake = new FakeQuery { InterfaceError = code };
            var error = Check.Throws<UsbException>(() => fake.Query());
            Check.Equal("WinUsb_QueryInterfaceSettings", error.Operation);
            Check.Equal(code, error.NativeErrorCode);
            Check.Equal(0, fake.Indices.Count);
            Check.True(!fake.File.IsClosed && !fake.Device.IsDisposed);
        }
    }

    private static void PipeFailure()
    {
        using var fake = new FakeQuery { FailedPipeIndex = 1 };
        var error = Check.Throws<UsbException>(() => fake.Query());
        Check.Equal("WinUsb_QueryPipe", error.Operation);
        Check.Equal(31, error.NativeErrorCode);
        Check.True(error.PipeId is null); // 当前只有枚举索引，不能把它错误地记成端点地址。
        Check.True(fake.Indices.SequenceEqual(new byte[] { 0, 1 }));
        Check.True(!fake.File.IsClosed && fake.FreeCalls == 0);
    }

    private static void Snapshot()
    {
        using var fake = new FakeQuery();
        var first = fake.Query();
        Check.Throws<NotSupportedException>(() => ((IList<UsbEndpoint>)first).Clear());
        Check.Throws<NotSupportedException>(() => ((IList<UsbEndpoint>)first)[0] = first[1]);
        fake.Pipes[0].PipeId = 0x83;
        var second = fake.Query();
        fake.Device.Dispose();
        Check.Equal((byte)0x81, first[0].PipeId);
        Check.Equal((byte)0x83, second[0].PipeId);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void Disposed()
    {
        using var fake = new FakeQuery();
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Device.QueryEndpoints());
        Check.Throws<ObjectDisposedException>(() => fake.Query());
        Check.Equal(0, fake.InterfaceCalls);
        Check.Equal(0, fake.Indices.Count);
    }

    private static void DisposeDuringQuery()
    {
        using var fake = new FakeQuery();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var disposeStarted = new ManualResetEventSlim();
        fake.BeforePipeResult = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)), "测试未放行管道查询。");
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0, "查询期间句柄已被释放。");
        };

        Task query = Task.Run(() => fake.Query());
        Task? dispose = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)), "查询没有进入测试边界。");
            dispose = Task.Factory.StartNew(() =>
            {
                disposeStarted.Set();
                fake.Device.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!dispose.Wait(TimeSpan.FromMilliseconds(100)), "查询未结束时 Dispose 已返回。");
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0);
        }
        finally
        {
            resume.Set();
            query.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            dispose?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void UnknownType()
    {
        using var fake = new FakeQuery();
        fake.Pipes[0].PipeType = (UsbPipeType)99;
        Check.Throws<InvalidDataException>(() => fake.Query());
        Check.True(!fake.Device.IsDisposed);
    }

    private sealed class FakeQuery : IDisposable
    {
        internal readonly SafeFileHandle File = new(123, ownsHandle: false);
        internal readonly UsbDevice Device;
        internal readonly List<byte> Indices = [];
        internal WinUsbPipeInformation[] Pipes =
        [
            new() { PipeId = 0x81, PipeType = UsbPipeType.Bulk, MaximumPacketSize = 512 },
            new() { PipeId = 0x02, PipeType = UsbPipeType.Interrupt, MaximumPacketSize = 64, Interval = 4 }
        ];
        internal byte ExpectedSettingIndex, SettingValue;
        internal int? InterfaceError;
        internal byte? FailedPipeIndex;
        internal int InterfaceCalls, FreeCalls;
        internal Action? BeforePipeResult;

        internal FakeQuery()
        {
            Device = UsbDevice.OpenCore("endpoint-test", _ => File, Initialize, _ =>
            {
                Interlocked.Increment(ref FreeCalls);
                return true;
            });
        }

        internal IReadOnlyList<UsbEndpoint> Query() => Device.QueryEndpointsCore(
            ExpectedSettingIndex, QueryInterface, QueryPipe);

        private static bool Initialize(SafeFileHandle file, out nint handle)
        {
            handle = 456;
            return true;
        }

        private bool QueryInterface(nint handle, byte settingIndex, out UsbInterfaceDescriptor descriptor)
        {
            Check.Equal((nint)456, handle);
            Check.Equal(ExpectedSettingIndex, settingIndex);
            Check.True(!File.IsClosed);
            InterfaceCalls++;
            descriptor = new UsbInterfaceDescriptor
            {
                InterfaceNumber = 3, AlternateSetting = SettingValue, NumEndpoints = (byte)Pipes.Length
            };
            Marshal.SetLastPInvokeError(InterfaceError ?? 5);
            return InterfaceError is null;
        }

        private bool QueryPipe(nint handle, byte settingIndex, byte pipeIndex,
            out WinUsbPipeInformation information)
        {
            Check.Equal((nint)456, handle);
            Check.Equal(ExpectedSettingIndex, settingIndex);
            Indices.Add(pipeIndex);
            BeforePipeResult?.Invoke();
            information = Pipes[pipeIndex];
            Marshal.SetLastPInvokeError(31);
            return FailedPipeIndex != pipeIndex;
        }

        public void Dispose() => Device.Dispose();
    }
}
