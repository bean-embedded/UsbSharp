#if WINDOWS
using WindowsDevice = UsbSharp.UsbDevice;
using WindowsInterface = UsbSharp.UsbInterface;
#else
using WindowsDevice = UsbSharp.WinUsb.UsbDevice;
using WindowsInterface = UsbSharp.WinUsb.UsbInterface;
#endif

namespace UsbSharp;

/// <summary>按 bInterfaceNumber 声明的接口视图。由所属设备统一释放。</summary>
public sealed class UsbClaimedInterface
{
    private readonly WindowsDevice? windows;
    private readonly WindowsInterface? associated;
    internal UsbClaimedInterface(WindowsDevice device, byte number, WindowsInterface? associated)
        => (windows, InterfaceNumber, this.associated) = (device, number, associated);

#if !WINDOWS
    private readonly Linux.UsbfsSession? linux;
    internal UsbClaimedInterface(Linux.UsbfsSession session, byte number)
        => (linux, InterfaceNumber) = (session, number);
#endif

    /// <summary>USB 描述符中的接口号。</summary>
    public byte InterfaceNumber { get; }

    /// <summary>取当前激活的非零端点。切换设置或重开会话后需要重新获取。</summary>
    public IReadOnlyList<UsbEndpoint> QueryActiveEndpoints()
    {
#if !WINDOWS
        if (linux is not null)
        {
            var descriptors = linux.LoadEndpoints(InterfaceNumber, out var setting);
            return Array.AsReadOnly(descriptors.Select(d => new UsbEndpoint(linux.Identity, InterfaceNumber, setting, d)).ToArray());
        }
#endif
        return windows!.QueryActive(associated?.AssociatedIndex);
    }

    /// <summary>按 bAlternateSetting 值切换，等待旧请求收尾。切换后旧端点失效。</summary>
    public Task SetAlternateSettingAsync(byte settingNumber)
    {
#if !WINDOWS
        if (linux is not null) return linux.SetAlternateAsync(InterfaceNumber, settingNumber);
#endif
        return associated is null ? windows!.SetAlternateSettingAsync(settingNumber) : associated.SetAlternateSettingAsync(settingNumber);
    }
}
