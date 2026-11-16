using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{
    internal enum UsbPipeType : int 
    {
        Control=0,
        Isochronous=1,
        Bulk=2,
        Interrupt=3
    }


    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WinUsbSetupPacket 
    {
        public byte RequestType;
        public byte Request;
        public ushort Value;
        public ushort Index;
        public ushort Length;
    }
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct WinUsbPipeInformation 
    {
        public UsbPipeType PipeType;
        public byte PipeId;
        public ushort MaximumPacketSize;
        public byte Interval;
    }

    [StructLayout(LayoutKind.Sequential,Pack =1)]
    internal struct UsbInterfaceDescriptor 
    {
        public byte Length, DescriptorType, InterfaceNumber, AlternateSetting;
        public byte NumEndpoints, InterfaceClass, InterfaceSubClass, InterfaceProtocol, InterfaceString;
    
    }

}
