using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal static class WinUsbNative
    {
        [DllImport("winusb.dll",SetLastError =true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out IntPtr interfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_Free(IntPtr interfaceHandle);

        [DllImport("winusb.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_FlushPipe(IntPtr interfaceHandle,byte pipeId);

        [DllImport("winusb.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_AbortPipe(IntPtr interfaceHandle, byte pipeId);


        internal static extern bool WinUsb_ControlTransfer(IntPtr interfaceHandle,WinUsbSetupPacket setupPacket, [In,Out] byte[] buffer,uint bufferLength,out uint lengthTransferred,);


    }
}
