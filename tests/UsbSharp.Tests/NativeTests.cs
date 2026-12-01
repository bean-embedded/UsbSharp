using System.Reflection;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static class NativeTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("ABI: SetupPacket 为 8 字节且字段偏移匹配", SetupPacket),
        ("ABI: PipeInformation 为 12 字节且保留自然对齐", PipeInformation),
        ("ABI: InterfaceDescriptor 为 9 字节", () => Check.Equal(9, Marshal.SizeOf<UsbInterfaceDescriptor>())),
        ("ABI: SP_DEVICE_INTERFACE_DATA 的指针宽度与偏移", DeviceInterfaceData),
        ("ABI: OVERLAPPED 的指针宽度与事件偏移", Overlapped),
        ("Native: 所有 DllImport 的真实导出均存在", Exports),
        ("Error: UsbException 保留操作、端点和 Win32 错误", ErrorContext),
    ];

    private static void SetupPacket()
    {
        Check.Equal(8, Marshal.SizeOf<WinUsbSetupPacket>());
        Offset<WinUsbSetupPacket>(nameof(WinUsbSetupPacket.Value), 2);
        Offset<WinUsbSetupPacket>(nameof(WinUsbSetupPacket.Index), 4);
        Offset<WinUsbSetupPacket>(nameof(WinUsbSetupPacket.Length), 6);
    }

    private static void PipeInformation()
    {
        Check.Equal(typeof(int), Enum.GetUnderlyingType(typeof(UsbPipeType)));
        Check.Equal(12, Marshal.SizeOf<WinUsbPipeInformation>());
        Offset<WinUsbPipeInformation>(nameof(WinUsbPipeInformation.PipeId), 4);
        Offset<WinUsbPipeInformation>(nameof(WinUsbPipeInformation.MaximumPacketSize), 6);
        Offset<WinUsbPipeInformation>(nameof(WinUsbPipeInformation.Interval), 8);
    }

    private static void DeviceInterfaceData()
    {
        Check.Equal(IntPtr.Size == 8 ? 32 : 28, Marshal.SizeOf<SpDeviceInterfaceData>());
        Offset<SpDeviceInterfaceData>(nameof(SpDeviceInterfaceData.InterfaceClassGuid), 4);
        Offset<SpDeviceInterfaceData>(nameof(SpDeviceInterfaceData.Flags), 20);
        Offset<SpDeviceInterfaceData>(nameof(SpDeviceInterfaceData.Reserved), 24);
    }

    private static void Overlapped()
    {
        Check.Equal(IntPtr.Size == 8 ? 32 : 20, Marshal.SizeOf<NativeOverlapped>());
        Offset<NativeOverlapped>(nameof(NativeOverlapped.EventHandle), IntPtr.Size == 8 ? 24 : 16);
    }

    private static void Offset<T>(string field, int expected) where T : struct
        => Check.Equal((nint)expected, Marshal.OffsetOf<T>(field));

    private static void Exports()
    {
        Type[] nativeTypes = [typeof(WinUsbNative), typeof(Kernel32Native), typeof(SetupApiNative)];
        foreach (var group in nativeTypes
            .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
            .Select(method => (Method: method, Import: method.GetCustomAttribute<DllImportAttribute>()))
            .Where(item => item.Import is not null)
            .GroupBy(item => item.Import!.Value))
        {
            nint module = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, group.Key));
            try
            {
                foreach (var item in group)
                {
                    string entry = item.Import!.EntryPoint ?? item.Method.Name;
                    Check.True(NativeLibrary.TryGetExport(module, entry, out _), $"缺少导出 {group.Key}!{entry}");
                }
            }
            finally { NativeLibrary.Free(module); }
        }
    }

    private static void ErrorContext()
    {
        var error = new UsbException("ReadPipe", 5, 0x81);
        Check.Equal("ReadPipe", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal((byte?)0x81, error.PipeId);
        Check.Equal(5, ((System.ComponentModel.Win32Exception)error.InnerException!).NativeErrorCode);
    }
}
