using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal static unsafe class Kernel32Native
    {
        [DllImport("kernel32.dll",EntryPoint ="CreateFileW", ExactSpelling = true, SetLastError = true,CharSet =CharSet.Unicode)]
        internal static extern SafeFileHandle CreateFile(string path,uint access,uint share,nint security,uint creation,uint flags,nint template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CancelIoEx(SafeFileHandle file,NativeOverlapped* overlapped);

        [DllImport("kernel32.dll",ExactSpelling =true,SetLastError =true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetEvent(nint handle);
    }
}
