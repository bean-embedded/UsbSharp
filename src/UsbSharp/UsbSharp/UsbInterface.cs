using UsbSharp.Interop;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

/// <summary>打开会话中的一个 WinUSB 关联接口。所属 UsbDevice 负责释放接口句柄。</summary>
#if WINDOWS
public sealed partial class UsbInterface
#else
internal sealed partial class UsbInterface
#endif
{
    private readonly UsbDevice _device;

    internal UsbInterface(UsbDevice device, byte associatedIndex, byte interfaceNumber)
    {
        _device = device;
        AssociatedIndex = associatedIndex;
        InterfaceNumber = interfaceNumber;
    }

    /// <summary>WinUsb_GetAssociatedInterface 使用的枚举索引。</summary>
    public byte AssociatedIndex { get; }

    /// <summary>从接口描述符读取的 bInterfaceNumber。</summary>
    public byte InterfaceNumber { get; }

    /// <summary>切换到指定的 bAlternateSetting 值。完成后请重新查询本接口的端点。</summary>
    public Task SetAlternateSettingAsync(byte settingNumber)
        => _device.SetAlternateSettingCore(AssociatedIndex, settingNumber,
            WinUsbNative.WinUsb_SetCurrentAlternateSetting, WinUsbNative.WinUsb_AbortPipe);

    /// <summary>查询该接口指定设置下的非零端点，保留当前激活设置。</summary>
    public IReadOnlyList<UsbEndpoint> QueryEndpoints(byte alternateSettingIndex = 0)
        => QueryEndpointsCore(alternateSettingIndex, WinUsbNative.WinUsb_QueryInterfaceSettings, WinUsbNative.WinUsb_QueryPipe);

    internal IReadOnlyList<UsbEndpoint> QueryEndpointsCore(byte alternateSettingIndex,
        UsbDevice.QueryInterface queryInterface, UsbDevice.QueryPipe queryPipe)
        => _device.QueryEndpointsCore(alternateSettingIndex, queryInterface, queryPipe, AssociatedIndex);
}
