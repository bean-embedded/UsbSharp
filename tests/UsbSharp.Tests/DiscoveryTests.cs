using System.Runtime.InteropServices;
using System.Text;
using UsbSharp;
using UsbSharp.Discovery;
using UsbSharp.Interop;

internal static class DiscoveryTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Enumerate: 零设备返回空快照并销毁集合", Empty),
        ("Enumerate: Unicode 路径、去重、排序和只读快照", Paths),
        ("Enumerate: 创建设备集合失败时保留错误", SetFailure),
        ("Enumerate: 枚举失败时释放集合", EnumFailure),
        ("Enumerate: 长度探测失败时保留错误", ProbeFailure),
        ("Enumerate: 读取前设备消失时报告错误并释放集合", DetailFailure),
        ("Enumerate: 拒绝无效探测长度", InvalidProbeLength),
        ("Enumerate: 拒绝无终止符的路径", MissingTerminator),
        ("Enumerate: 拒绝空路径", EmptyPath),
        ("Enumerate: 拒绝超出分配大小的返回长度", InvalidResultLength),
        ("Enumerate: VID/PID 同时精确匹配且保留多个接口", MatchUsbIds),
        ("Enumerate: USB ID 属性缺少时跳过，读取失败保留原生错误", UsbIdPropertyErrors),
        ("Enumerate: 拒绝无效 USB ID 属性类型和长度", InvalidUsbIdProperty),
        ("System: 按 VID/PID 枚举返回通用 WinUSB 类接口", SystemWinUsbEnumeration),
        ("System: 随机未注册接口类返回空集合", () => Check.Equal(0, UsbDeviceEnumerator.Enumerate(Guid.NewGuid()).Count)),
        ("System: 真实 SetupAPI 枚举 USB 接口但不打开设备", SystemEnumeration),
    ];

    private static void Empty()
    {
        var fake = new FakeEnumeration();
        Check.Equal(0, fake.Run().Count);
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void Paths()
    {
        var fake = new FakeEnumeration(@"\\?\usb#设备B", @"\\?\USB#设备b", @"\\?\usb#设备A");
        var devices = fake.Run();
        Check.Equal(2, devices.Count);
        Check.Equal(@"\\?\usb#设备A", devices[0].DevicePath);
        Check.Equal(@"\\?\usb#设备B", devices[1].DevicePath);
        Check.True(devices.All(item => item.InterfaceClassGuid == fake.ClassGuid));
        Check.Throws<NotSupportedException>(() => ((IList<UsbDeviceInfo>)devices).Clear());
        Check.Equal(1, fake.DestroyCalls);
        Check.Equal(3, fake.DetailCalls);
    }

    private static void SetFailure()
    {
        var fake = new FakeEnumeration { SetError = 5 };
        var error = Check.Throws<UsbException>(() => fake.Run());
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal("SetupDiGetClassDevsW", error.Operation);
        Check.Equal(0, fake.DestroyCalls);
    }

    private static void EnumFailure()
    {
        var fake = new FakeEnumeration { EnumError = 5 };
        var error = Check.Throws<UsbException>(() => fake.Run());
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal("SetupDiEnumDeviceInterfaces", error.Operation);
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void ProbeFailure()
    {
        var fake = new FakeEnumeration("path") { ProbeError = 5 };
        Check.Equal(5, Check.Throws<UsbException>(() => fake.Run()).NativeErrorCode);
        Check.Equal(0, fake.DetailCalls);
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void DetailFailure()
    {
        var fake = new FakeEnumeration("path") { DetailError = 1167 };
        var error = Check.Throws<UsbException>(() => fake.Run());
        Check.Equal(1167, error.NativeErrorCode);
        Check.Equal("SetupDiGetDeviceInterfaceDetailW", error.Operation);
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void InvalidProbeLength()
    {
        foreach (uint invalid in new uint[] { 0, 4, 7 })
        {
            var fake = new FakeEnumeration("path") { ProbeLength = invalid };
            Check.Throws<InvalidDataException>(() => fake.Run());
            Check.Equal(0, fake.DetailCalls);
            Check.Equal(1, fake.DestroyCalls);
        }
    }

    private static void MissingTerminator()
    {
        var fake = new FakeEnumeration("path") { IncludeTerminator = false };
        Check.Throws<InvalidDataException>(() => fake.Run());
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void EmptyPath()
    {
        var fake = new FakeEnumeration("");
        Check.Throws<InvalidDataException>(() => fake.Run());
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void InvalidResultLength()
    {
        var fake = new FakeEnumeration("path") { InflateResultLength = true };
        Check.Throws<InvalidDataException>(() => fake.Run());
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void SystemEnumeration()
    {
        Guid usbClass = new("a5dcbf10-6530-11d2-901f-00c04fb951ed");
        var devices = UsbDeviceEnumerator.Enumerate(usbClass);
        foreach (var device in devices)
        {
            Check.Equal(usbClass, device.InterfaceClassGuid);
            Check.True(device.DevicePath.StartsWith(@"\\?\", StringComparison.Ordinal));
        }
        Console.WriteLine($"INFO 真实 SetupAPI 返回 {devices.Count} 个 USB 接口；未打开设备。");
    }

    private static void MatchUsbIds()
    {
        var fake = new FakeEnumeration("opaque-B", "wrong-vendor", "wrong-product", "opaque-A", "OPAQUE-b");
        (ushort Vendor, ushort Product)[] ids = [(0xd234, 0x0027), (0x1234, 0x0027), (0xd234, 0x0127),
            (0xd234, 0x0027), (0xd234, 0x0027)];
        var result = fake.Run((0xd234, 0x0027), Property((index, key) =>
            (key == 2 ? ids[index].Vendor : ids[index].Product, 0, 5, 2)));
        Check.Equal(2, result.Count);
        Check.Equal("opaque-A", result[0].DevicePath);
        Check.Equal("opaque-B", result[1].DevicePath);
        Check.Equal(3, fake.DetailCalls);
        Check.Equal(1, fake.DestroyCalls);
    }

    private static void UsbIdPropertyErrors()
    {
        var fake = new FakeEnumeration("missing-vendor", "missing-product", "zero-ids");
        var result = fake.Run((0, 0), Property((index, key) => (0, (index, key) is (0, 2) or (1, 3) ? 1168 : 0, 5, 2)));
        Check.Equal("zero-ids", result.Single().DevicePath);
        var denied = new FakeEnumeration("inaccessible");
        var error = Check.Throws<UsbException>(() => denied.Run((0, 0), Property((_, _) => (0, 5, 0, 0))));
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal("SetupDiGetDeviceInterfacePropertyW", error.Operation);
        Check.Equal(1, denied.DestroyCalls);
    }

    private static void InvalidUsbIdProperty()
    {
        foreach (var (type, size) in new[] { (7u, 2u), (5u, 1u) })
        {
            var fake = new FakeEnumeration("bad-property");
            Check.Throws<InvalidDataException>(() => fake.Run((0, 0), Property((_, _) => (0, 0, type, size))));
            Check.Equal(1, fake.DestroyCalls);
        }
    }

    private static UsbDeviceEnumerator.GetUInt16Property Property(
        Func<int, uint, (ushort Value, int Error, uint Type, uint Size)> read)
        => (nint set, ref SpDeviceInterfaceData data, in DevPropKey key, out uint type, out ushort value,
            uint capacity, out uint required, uint flags) =>
        {
            Check.Equal((nint)123, set);
            Check.Equal(new Guid("95e127b5-79cc-4e83-9c9e-8422187b3e0e"), key.FormatId);
            Check.True(key.PropertyId is 2 or 3);
            Check.Equal(2u, capacity);
            Check.Equal(0u, flags);
            (value, int error, type, required) = read((int)data.Reserved, key.PropertyId);
            Marshal.SetLastPInvokeError(error);
            return error == 0;
        };

    private static void SystemWinUsbEnumeration()
    {
        // 在没有目标板卡的 runner 上也执行系统调用。不能假定机器上恰好有一个匹配。
        foreach (var info in UsbDeviceEnumerator.Enumerate(0x34b7, 0x6877))
            Check.Equal(new Guid("dee824ef-729b-4a0e-9c14-b7117d33a817"), info.InterfaceClassGuid);
    }

    private sealed class FakeEnumeration(params string[] paths)
    {
        internal readonly Guid ClassGuid = Guid.NewGuid();
        internal int? SetError, EnumError, ProbeError, DetailError;
        internal uint? ProbeLength;
        internal bool IncludeTerminator = true, InflateResultLength;
        internal int DestroyCalls, DetailCalls;

        internal IReadOnlyList<UsbDeviceInfo> Run((ushort Vendor, ushort Product)? ids = null,
            UsbDeviceEnumerator.GetUInt16Property? getProperty = null) => UsbDeviceEnumerator.EnumerateCore(
            ClassGuid, GetSet, Enumerate, Detail, Destroy, ids, getProperty);

        private nint GetSet(in Guid classGuid, string? enumerator, nint parent, uint flags)
        {
            Check.Equal(ClassGuid, classGuid);
            Check.True(enumerator is null);
            Check.Equal((nint)0, parent);
            Check.Equal(NativeConstants.DIGCF_PRESENT | NativeConstants.DIGCF_DEVICEINTERFACE, flags);
            if (SetError is int error)
            {
                Marshal.SetLastPInvokeError(error);
                return -1;
            }
            return 123;
        }

        private bool Enumerate(nint set, nint device, in Guid classGuid, uint index,
            ref SpDeviceInterfaceData data)
        {
            Check.Equal((nint)123, set);
            Check.Equal((nint)0, device);
            Check.Equal(ClassGuid, classGuid);
            Check.Equal((uint)Marshal.SizeOf<SpDeviceInterfaceData>(), data.Size);
            if (EnumError is int error)
            {
                Marshal.SetLastPInvokeError(error);
                return false;
            }
            if (index >= paths.Length)
            {
                Marshal.SetLastPInvokeError(NativeConstants.ERROR_NO_MORE_ITEMS);
                return false;
            }
            data.Reserved = index;
            return true;
        }

        private bool Detail(nint set, ref SpDeviceInterfaceData data, nint detail,
            uint size, out uint required, nint deviceInfo)
        {
            string path = paths[checked((int)data.Reserved)];
            // 最少容纳 x64 cbSize；路径仍从 +4 开始。
            byte[] encoded = Encoding.Unicode.GetBytes(path + (IncludeTerminator ? "\0" : "xx"));
            required = Math.Max(8u, checked((uint)encoded.Length + 4));
            if (detail == 0)
            {
                Check.Equal(0u, size);
                required = ProbeLength ?? required;
                Marshal.SetLastPInvokeError(ProbeError ?? NativeConstants.ERROR_INSUFFICIENT_BUFFER);
                return false;
            }

            DetailCalls++;
            Check.Equal(IntPtr.Size == 8 ? 8 : 6, Marshal.ReadInt32(detail));
            Check.Equal(required, size);
            if (DetailError is int error)
            {
                Marshal.SetLastPInvokeError(error);
                return false;
            }
            Marshal.Copy(encoded, 0, detail + 4, encoded.Length);
            if (InflateResultLength) required += 2;
            // 成功后留下非零错误码，验证调用方不会误判失败。
            Marshal.SetLastPInvokeError(5);
            return true;
        }

        private bool Destroy(nint set)
        {
            Check.Equal((nint)123, set);
            DestroyCalls++;
            Marshal.SetLastPInvokeError(6);
            return true;
        }
    }
}
