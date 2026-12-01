using System;
using System.Collections.Generic;
using System.Text;

namespace UsbSharp
{
    /// <summary>一次枚举得到的设备接口信息，不持有设备句柄。</summary>
    public sealed record UsbDeviceInfo(string DevicePath, Guid InterfaceClassGuid);
}
