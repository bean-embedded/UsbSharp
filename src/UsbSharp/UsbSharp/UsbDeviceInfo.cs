#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

/// <summary>一次枚举得到的设备接口信息，不持有设备句柄。</summary>
#if WINDOWS
public sealed partial record UsbDeviceInfo(string DevicePath, Guid InterfaceClassGuid)
#else
internal sealed partial record UsbDeviceInfo(string DevicePath, Guid InterfaceClassGuid)
#endif
{
    /// <summary>通过此快照的接口路径打开新的 WinUSB 会话，由调用方释放。</summary>
    /// <remarks>枚举与打开之间设备可能已经移除。持有快照不会保留设备连接。</remarks>
    /// <exception cref="UsbException">打开接口路径或初始化 WinUSB 失败。</exception>
    public UsbDevice Open() => UsbDevice.Open(DevicePath);
}
