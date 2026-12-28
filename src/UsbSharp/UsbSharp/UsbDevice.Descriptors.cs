using System.Buffers;
using System.Runtime.InteropServices;
using UsbSharp.Descriptors;
using UsbSharp.Interop;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

/// <summary>WinUSB 报告的连接速率范围。</summary>
#if WINDOWS
public enum UsbConnectionSpeed
#else
internal enum UsbConnectionSpeed
#endif
{
    /// <summary>驱动的取值无法识别。</summary>
    Unknown,
    /// <summary>全速或更低。</summary>
    FullSpeedOrLower,
    /// <summary>全速。</summary>
    FullSpeed,
    /// <summary>高速或更高。</summary>
    HighSpeedOrHigher
}

sealed partial class UsbDevice
{
    /// <summary>读取 VID、PID、版本、字符串索引及配置数。</summary>
    public UsbDeviceDescriptor ReadDeviceDescriptor()
    {
        Span<byte> buffer = stackalloc byte[18];
        return UsbDeviceDescriptor.Parse(buffer[..ReadDescriptor(1, 0, 0, buffer)]);
    }
    /// <summary>读取字符串描述符零中的 LANGID 列表。</summary>
    public IReadOnlyList<ushort> ReadSupportedLanguageIds()
    {
        Span<byte> buffer = stackalloc byte[255];
        return UsbDeviceDescriptor.Languages(buffer[..ReadDescriptor(3, 0, 0, buffer)]);
    }
    /// <summary>读取指定语言的 Unicode 字符串。索引须为非零。</summary>
    public string ReadStringDescriptor(byte descriptorIndex, ushort languageId)
    {
        ArgumentOutOfRangeException.ThrowIfZero(descriptorIndex);
        Span<byte> buffer = stackalloc byte[255];
        return UsbDeviceDescriptor.Text(buffer[..ReadDescriptor(3, descriptorIndex, languageId, buffer)]);
    }
    /// <summary>按配置索引读取配置树。</summary>
    public UsbConfigurationDescriptor ReadConfiguration(byte descriptorIndex = 0) =>
        UsbConfigurationDescriptor.Parse(ReadConfigurationDescriptor(descriptorIndex));

    /// <summary>按 bConfigurationValue 查找配置。设备未声明此配置时抛出 KeyNotFoundException。</summary>
    public UsbConfigurationDescriptor ReadConfigurationByValue(byte configurationValue)
    {
        int count = ReadDeviceDescriptor().ConfigurationCount;
        for (int i = 0; i < count; i++)
        {
            var config = ReadConfiguration((byte)i);
            if (config.ConfigurationValue == configurationValue) return config;
        }
        throw new KeyNotFoundException($"设备未声明配置 {configurationValue}。");
    }
    /// <summary>通过 GET_CONFIGURATION 获取当前配置。未配置时返回 null。</summary>
    public UsbConfigurationDescriptor? ReadActiveConfiguration()
    {
        Span<byte> value = stackalloc byte[1];
        if (ControlTransfer(0x80, 8, 0, 0, value) != 1) throw new InvalidDataException("GET_CONFIGURATION 应返回一个字节。");
        return value[0] == 0 ? null : ReadConfigurationByValue(value[0]);
    }
    /// <summary>读取 BOS 并保留未知能力。设备或驱动不支持时报告原生错误。</summary>
    public UsbBosDescriptor ReadBosDescriptor()
    {
        var bytes = ArrayPool<byte>.Shared.Rent(ushort.MaxValue);
        try { return UsbBosDescriptor.Parse(bytes.AsSpan(0, ReadDescriptor(15, 0, 0, bytes.AsSpan(0, ushort.MaxValue)))); }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }
    /// <summary>查询 WinUSB 报告的当前工作速率。高速档可能包含更高速率。</summary>
    public UsbConnectionSpeed GetConnectionSpeed()
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            uint size = 1;
            if (!WinUsbNative.WinUsb_QueryDeviceInformation(_interfaceHandle, 1, ref size, out byte speed))
                throw new UsbException("WinUsb_QueryDeviceInformation", Marshal.GetLastPInvokeError());
            if (size != 1) throw new InvalidDataException("DEVICE_SPEED 应返回一个字节。");
            return speed switch
            {
                1 => UsbConnectionSpeed.FullSpeedOrLower,
                2 => UsbConnectionSpeed.FullSpeed,
                3 => UsbConnectionSpeed.HighSpeedOrHigher,
                _ => UsbConnectionSpeed.Unknown
            };
        }
    }
}
