using System.Runtime.InteropServices;
using UsbSharp.Interop;

namespace UsbSharp;

public sealed partial record UsbDeviceInfo
{
    /// <summary>读取 Windows 提供的全部物理位置路径。属性缺失时返回空列表，换端口可能改变路径。</summary>
    public unsafe IReadOnlyList<string> ReadLocationPaths()
    {
        nint set = SetupApiNative.SetupDiCreateDeviceInfoList(0, 0);
        if (set == -1) throw Error("SetupDiCreateDeviceInfoList");
        try
        {
            var iface = new SpDeviceInterfaceData { Size = (uint)sizeof(SpDeviceInterfaceData) };
            if (!SetupApiNative.SetupDiOpenDeviceInterfaceW(set, DevicePath, 0, ref iface)) throw Error("SetupDiOpenDeviceInterfaceW");
            // 长度探测同时填充 SP_DEVINFO_DATA，属性位于 devnode 上。
            var node = new SpDevInfoData { Size = (uint)sizeof(SpDevInfoData) };
            if (!SetupApiNative.SetupDiGetDeviceInterfaceDetail(set, ref iface, 0, 0, out _, (nint)(&node)) &&
                Marshal.GetLastPInvokeError() != NativeConstants.ERROR_INSUFFICIENT_BUFFER) throw Error("SetupDiGetDeviceInterfaceDetailW");
            DevPropKey key = new(new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 37);
            byte[] buffer = [];
            while (true)
            {
                fixed (byte* data = buffer)
                {
                    if (SetupApiNative.SetupDiGetDevicePropertyW(set, ref node, in key, out uint type, data, (uint)buffer.Length, out uint size, 0))
                    {
                        if (type != 0x2012 || size > buffer.Length || (size & 1) != 0) throw new InvalidDataException("LocationPaths 属性格式无效。");
                        var chars = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, (int)size));
                        if (chars.Length < 2 || chars[^1] != '\0' || chars[^2] != '\0') throw new InvalidDataException("LocationPaths 缺少列表终止符。");
                        return Array.AsReadOnly(chars.ToString().Split('\0', StringSplitOptions.RemoveEmptyEntries));
                    }
                    int error = Marshal.GetLastPInvokeError();
                    if (error == NativeConstants.ERROR_NOT_FOUND) return Array.Empty<string>();
                    if (error != NativeConstants.ERROR_INSUFFICIENT_BUFFER) throw new UsbException("SetupDiGetDevicePropertyW", error);
                    if (size <= buffer.Length) throw new InvalidDataException("LocationPaths 返回无效的缓冲区大小。");
                    buffer = new byte[checked((int)size)];
                }
            }
        }
        finally { SetupApiNative.SetupDiDestroyDeviceInfoList(set); }
        static UsbException Error(string operation) => new(operation, Marshal.GetLastPInvokeError());
    }
}
