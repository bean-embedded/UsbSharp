using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal static unsafe class WinUsbNative
    {
        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_QueryDeviceInformation(nint handle, uint informationType, ref uint length, out byte speed);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_Initialize(SafeFileHandle deviceHandle, out nint interfaceHandle);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_Free(nint interfaceHandle);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_GetAssociatedInterface(nint initialHandle, byte associatedIndex,
            out nint associatedHandle);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_GetDescriptor(nint interfaceHandle, byte descriptorType,
            byte index, ushort languageId, byte* buffer, uint bufferLength, out uint lengthTransferred);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_ResetPipe(nint interfaceHandle, byte pipeId);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_FlushPipe(nint interfaceHandle, byte pipeId);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_AbortPipe(nint interfaceHandle, byte pipeId);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_ControlTransfer(nint interfaceHandle, WinUsbSetupPacket setupPacket, byte* buffer, uint bufferLength, uint* lengthTransferred, NativeOverlapped* overlapped);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_ReadPipe(nint interfaceHandle, byte pipeId, byte* buffer, uint bufferLength, uint* lengthTransferred, NativeOverlapped* overlapped);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_WritePipe(nint interfaceHandle, byte pipeId, byte* buffer, uint bufferLength, uint* lengthTransferred, NativeOverlapped* overlapped);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_GetOverlappedResult(nint interfaceHandle, NativeOverlapped* overlapped, out uint transferred, [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_QueryInterfaceSettings(nint interfaceHandle,byte alternate,out UsbInterfaceDescriptor descriptor);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_QueryPipe(nint interfaceHandle, byte alternate, byte index, out WinUsbPipeInformation information);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_GetCurrentAlternateSetting(nint interfaceHandle, out byte settingNumber);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_SetCurrentAlternateSetting(nint interfaceHandle, byte settingNumber);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_SetPipePolicy(nint interfaceHandle, byte pipe, uint policy, uint valueLength, void* value);

        [DllImport("winusb.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool WinUsb_GetPipePolicy(nint interfaceHandle,byte pipe,uint policy,ref uint valueLength,void* value);


    }
}
