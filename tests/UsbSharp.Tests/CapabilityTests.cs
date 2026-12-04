using System.Buffers.Binary;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Descriptors;
using UsbSharp.Discovery;
using UsbSharp.Interop;
using Fake = PipeTransferTests.FakeTransfer;

internal static class CapabilityTests
{
    internal static readonly (string Name, Action Run)[] Cases = [
        ("描述符: 设备、LANGID、Unicode 与损坏输入", Identity),
        ("描述符: 复合接口、备用设置、未知类型与端点伴随", Tree),
        ("描述符: BOS 设备能力与截断", Bos),
        ("控制: 关联接口路由、厂商短读及无数据 OUT", Control),
        ("控制: 在途取消和关闭等待原生终态", ControlDrain),
        ("管道: 超时进度只保留有效的读取终态计数", Progress),
        ("监听: 型号过滤与移除时保留连接代数", () => Filtered().GetAwaiter().GetResult())];

    private static void Identity()
    {
        byte[] device = [18, 1, 0x10, 2, 0xef, 2, 1, 64, 0xb7, 0x34, 0x77, 0x68, 4, 3, 1, 2, 0, 1];
        var descriptor = UsbDeviceDescriptor.Parse(device);
        Check.Equal((ushort)0x34b7, descriptor.VendorId);
        Check.Equal((ushort)0x6877, descriptor.ProductId);
        Check.Equal((ushort)0x304, descriptor.DeviceVersionBcd);
        Check.Equal((byte)0, descriptor.SerialNumberIndex);
        Check.Throws<InvalidDataException>(() => UsbDeviceDescriptor.Parse(device[..17]));
        Check.True(UsbDeviceDescriptor.Languages([6, 3, 9, 4, 4, 8]).SequenceEqual(new ushort[] { 0x409, 0x804 }));
        Check.Equal("中😀", UsbDeviceDescriptor.Text([8, 3, 0x2d, 0x4e, 0x3d, 0xd8, 0x00, 0xde]));
        foreach (byte[] bad in new byte[][] { [4, 2, 0, 0], [3, 3, 0], [4, 3], [4, 3, 0, 0xd8] })
            Check.Throws<InvalidDataException>(() => UsbDeviceDescriptor.Text(bad));
    }

    private static void Tree()
    {
        byte[] raw = [9,2,0,0,2,5,2,0x80,25, 3,0xff,44, 9,4,2,0,0,0xff,1,2,3,
            9,4,2,7,1,0xff,1,2,3, 3,0x24,42, 7,5,0x81,2,0,4,1, 6,0x30,3,1,0,8,
            3,0x25,43, 9,4,5,0,0,3,1,0,0];
        BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(2), (ushort)raw.Length);
        var config = UsbConfigurationDescriptor.Parse(raw);
        var alt = config.Interfaces[0].AlternateSettings[1]; var ep = alt.Endpoints.Single();
        Check.Equal((byte)5, config.ConfigurationValue); Check.Equal((byte)7, alt.AlternateSetting);
        Check.Equal((byte)2, config.Interfaces[0].InterfaceNumber); Check.Equal((byte)0x81, ep.Address);
        Check.Equal((ushort)2048, ep.Companion!.BytesPerInterval); raw[11] = 99;
        Check.Equal((byte)44, config.ExtraDescriptors[0].Span[2]); Check.Equal((byte)42, alt.ExtraDescriptors[0].Span[2]);
        Check.Equal((byte)43, ep.ExtraDescriptors[0].Span[2]); Check.Throws<InvalidDataException>(() => UsbConfigurationDescriptor.Parse(raw[..^1]));
        raw[24] = 0; Check.Throws<InvalidDataException>(() => UsbConfigurationDescriptor.Parse(raw));
    }

    private static void Bos()
    {
        byte[] data = [5, 15, 10, 0, 1, 5, 16, 0xd7, 7, 8];
        var entry = UsbBosDescriptor.Parse(data).Capabilities.Single();
        Check.Equal((byte)0xd7, entry.CapabilityType); Check.Equal((byte)8, entry.Raw.Span[4]);
        byte[] ss = [5, 15, 15, 0, 1, 10, 16, 3, 2, 14, 0, 3, 10, 0x20, 0];
        var speed = UsbBosDescriptor.Parse(ss).Capabilities.Single().SuperSpeed!;
        Check.Equal((ushort)14, speed.SupportedSpeeds);
        Check.Equal((ushort)32, speed.U2DeviceExitLatency);
        ss[7] = 4; Check.Throws<InvalidDataException>(() => UsbBosDescriptor.Parse(ss));
        data[5] = 2; Check.Throws<InvalidDataException>(() => UsbBosDescriptor.Parse(data));
        data[5] = 5; data[4] = 2; Check.Throws<InvalidDataException>(() => UsbBosDescriptor.Parse(data));
    }

    private static unsafe void Control()
    {
        using var fake = new Fake(); var d = fake.Device;
        var assoc = d.GetAssociatedInterfaceCore(0, (nint _, byte _, out nint h) => { h = 777; return true; },
            (nint _, byte _, out UsbInterfaceDescriptor desc) => { desc = new() { InterfaceNumber = 5 }; return true; });
        var read = new byte[16];
        var task = d.ControlAsync(0, true, UsbRequestType.Vendor, UsbRequestRecipient.Interface, 42, 7, 0x1205, read, default,
            (h, setup, p, n, count, ov) =>
            {
                Check.Equal((nint)777, h); Check.Equal((byte)0xc1, setup.RequestType);
                Check.Equal((ushort)0x1205, setup.Index); Check.Equal((ushort)16, setup.Length); Check.True(ov != null && count == null); p[0] = 13; return true;
            },
            (NativeOverlapped* _, out uint n) => { n = 1; return true; });
        Check.Equal(1, task.GetAwaiter().GetResult()); Check.Equal((byte)13, read[0]);
        Check.Throws<ArgumentException>(() => assoc.ControlReadAsync(UsbRequestType.Class, UsbRequestRecipient.Interface, 1, 0, 6, read));
        Check.Throws<ArgumentException>(() => assoc.ControlReadAsync(UsbRequestType.Vendor, UsbRequestRecipient.Device, 1, 0, 0, read));
        Check.Throws<ArgumentOutOfRangeException>(() => d.ControlWriteAsync(UsbRequestType.Vendor, UsbRequestRecipient.Device, 2, 0, 0, new byte[4097]));
        var write = d.ControlAsync(null, false, UsbRequestType.Vendor, UsbRequestRecipient.Device, 2, 0, 0, default, default,
            (_, setup, _, n, _, _) => { Check.Equal((byte)0x40, setup.RequestType); Check.Equal(0u, n); return true; },
            (NativeOverlapped* _, out uint n) => { n = 0; return true; }); Check.Equal(0, write.Result);
    }

    private static unsafe void ControlDrain()
    {
        using var fake = new Fake(); using var token = new CancellationTokenSource(); using var canceled = new ManualResetEventSlim();
        nint signal = 0; int terminal = 0;
        var task = fake.Device.ControlAsync(null, true, UsbRequestType.Vendor, UsbRequestRecipient.Device, 42, 0, 0, new byte[8], token.Token,
            (_, _, _, _, _, ov) => { signal = ov->EventHandle & ~1; Marshal.SetLastPInvokeError(997); return false; },
            (NativeOverlapped* _, out uint n) => { n = 0; Marshal.SetLastPInvokeError(Volatile.Read(ref terminal) == 0 ? 996 : 995); return false; },
            _ => { canceled.Set(); return true; });
        token.Cancel(); bool requested = canceled.Wait(3000); var close = fake.Device.DisposeAsync().AsTask();
        bool held = !close.IsCompleted && !task.IsCompleted && !fake.File.IsClosed;
        Volatile.Write(ref terminal, 1); Check.True(Kernel32Native.SetEvent(signal));
        Check.Equal(token.Token, Check.Throws<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult()).CancellationToken);
        close.WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult(); Check.True(requested && held && fake.File.IsClosed);
    }

    private static unsafe void Progress()
    {
        using var fake = new Fake();
        foreach (var (input, code, reported, expected) in new (bool, int, uint, int?)[] {
            (true, 121, 0, null), (true, 121, 3, 3), (true, 121, 5, null),
            (true, 31, 3, null), (false, 121, 3, null) })
        {
            var task = fake.Device.TransferAsyncCore(input ? fake.Input : fake.Output, new byte[4], input,
                fake.GetCurrent, (_, _, _, _, _, _) => true,
                (nint _, NativeOverlapped* _, out uint count) => { count = reported; Marshal.SetLastPInvokeError(code); return false; });
            var error = Check.Throws<UsbException>(() => task.GetAwaiter().GetResult());
            Check.Equal(expected, error.ReportedReadBytes);
        }
        using var stop = new CancellationTokenSource(); stop.Cancel();
        var cancelled = fake.Device.ReadWithProgressAsync(fake.Input, new byte[4], stop.Token);
        Check.Equal(stop.Token, Check.Throws<OperationCanceledException>(() => cancelled.GetAwaiter().GetResult()).CancellationToken);
    }

    private static async Task Filtered()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        UsbNotificationQueue? queue = null; int lookups = 0;
        var source = UsbDeviceWatcher.WatchCore(Guid.Empty, (_, q) => { queue = q; return new CancellationTokenSource(); }, _ => [], stop.Token,
            path => { lookups++; return path == "target"; });
        await using var changes = source.GetAsyncEnumerator(); var first = changes.MoveNextAsync().AsTask();
        queue!.Post(new(NoticeKind.Arrival, "other")); queue.Post(new(NoticeKind.Arrival, "target"));
        Check.True(await first); var added = changes.Current; queue.Post(new(NoticeKind.Removal, "other")); queue.Post(new(NoticeKind.Removal, "TARGET"));
        Check.True(await changes.MoveNextAsync()); Check.Equal(UsbDeviceChangeKind.Removed, changes.Current.Kind);
        Check.Equal(added.Generation, changes.Current.Generation); Check.Equal(2, lookups);
    }
}
