using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace UsbSharp.Interop
{

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpDevInfoData
    {
        internal uint Size;
        internal Guid ClassGuid;
        internal uint DevInst;
        internal nuint Reserved;
    }

    // DEVPROPKEY (devpropdef.h): GUID fmtid; DWORD pid.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly struct DevPropKey(Guid formatId, uint propertyId)
    {
        internal readonly Guid FormatId = formatId;
        internal readonly uint PropertyId = propertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SpDeviceInterfaceData 
    {
        public uint Size;
        public Guid InterfaceClassGuid;

        public uint Flags;

        public nuint Reserved;
        
    }
}
