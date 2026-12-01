using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal static unsafe class SetupApiNative
    {
        [DllImport("setupapi.dll",EntryPoint ="SetupDiGetClassDevsW",ExactSpelling =true,CharSet =CharSet.Unicode,SetLastError =true)]
        internal static extern nint SetupDiGetClassDevs(in Guid classGuid,string? enumerator,nint parent,uint flags);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiEnumDeviceInterfaces(nint set,nint device,in Guid classGuid,uint index,ref SpDeviceInterfaceData data);

        [DllImport("setupapi.dll",EntryPoint ="SetupDiGetDeviceInterfaceDetailW", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiGetDeviceInterfaceDetail(nint set,ref SpDeviceInterfaceData data,nint detail,uint detailSize,out uint required,nint deviceInfo);

        [DllImport("setupapi.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetupDiDestroyDeviceInfoList(nint set);

    }
}
