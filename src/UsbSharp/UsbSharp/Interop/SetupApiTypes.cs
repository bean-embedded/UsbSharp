using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpDeviceInterfaceData 
    {
        public uint Size;
        public Guid InterfaceClassGuid;

        public uint Flags;

        public nuint Reserved;
        
    }
}
