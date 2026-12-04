using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal static unsafe class SetupApiNative
    {
        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        internal static extern nint SetupDiCreateDeviceInfoList(nint classGuid, nint parent);

        [DllImport("setupapi.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiOpenDeviceInterfaceW(nint set, string path, uint flags, ref SpDeviceInterfaceData data);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDevicePropertyW(nint set, ref SpDevInfoData node, in DevPropKey key,
            out uint type, byte* buffer, uint capacity, out uint size, uint flags);

        [DllImport("setupapi.dll",EntryPoint ="SetupDiGetClassDevsW",ExactSpelling =true,CharSet =CharSet.Unicode,SetLastError =true)]
        internal static extern nint SetupDiGetClassDevs(in Guid classGuid,string? enumerator,nint parent,uint flags);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(nint set,nint device,in Guid classGuid,uint index,ref SpDeviceInterfaceData data);

        // 只用于 WinUSB 的两个 UINT16 属性。缓冲区容量以字节计。
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceInterfacePropertyW", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetInterfaceUInt16Property(nint set, ref SpDeviceInterfaceData data,
            in DevPropKey key, out uint type, out ushort value, uint capacity, out uint required, uint flags);

        [DllImport("setupapi.dll",EntryPoint ="SetupDiGetDeviceInterfaceDetailW", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(nint set,ref SpDeviceInterfaceData data,nint detail,uint detailSize,out uint required,nint deviceInfo);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(nint set);

    }
}
