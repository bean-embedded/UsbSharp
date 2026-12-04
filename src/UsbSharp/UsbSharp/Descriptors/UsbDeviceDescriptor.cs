using System.Buffers.Binary;
using System.Text;

namespace UsbSharp.Descriptors;

/// <summary>USB 设备描述符。版本字段保留原始 BCD 值，字符串索引 0 表示设备未声明。</summary>
public sealed record UsbDeviceDescriptor(ushort UsbVersionBcd, byte DeviceClass, byte DeviceSubClass,
    byte DeviceProtocol, byte MaxPacketSize0, ushort VendorId, ushort ProductId, ushort DeviceVersionBcd,
    byte ManufacturerIndex, byte ProductIndex, byte SerialNumberIndex, byte ConfigurationCount)
{
    /// <summary>解析一个完整的 18 字节设备描述符。</summary>
    public static UsbDeviceDescriptor Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length != 18 || data[0] != 18 || data[1] != 1) throw new InvalidDataException("USB 设备描述符无效。");
        return new(BinaryPrimitives.ReadUInt16LittleEndian(data[2..]), data[4], data[5], data[6], data[7],
            BinaryPrimitives.ReadUInt16LittleEndian(data[8..]), BinaryPrimitives.ReadUInt16LittleEndian(data[10..]),
            BinaryPrimitives.ReadUInt16LittleEndian(data[12..]), data[14], data[15], data[16], data[17]);
    }

    private static readonly UnicodeEncoding Utf16 = new(false, false, true);
    private static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || (data.Length & 1) != 0 || data[0] != data.Length || data[1] != 3)
            throw new InvalidDataException("USB 字符串描述符头或长度无效。");
        return data[2..];
    }

    internal static IReadOnlyList<ushort> Languages(ReadOnlySpan<byte> data)
    {
        var bytes = Payload(data);
        if (bytes.IsEmpty) throw new InvalidDataException("语言描述符没有 LANGID。");
        ushort[] ids = new ushort[bytes.Length / 2];
        for (int i = 0; i < ids.Length; i++) ids[i] = BinaryPrimitives.ReadUInt16LittleEndian(bytes[(2 * i)..]);
        return Array.AsReadOnly(ids);
    }

    internal static string Text(ReadOnlySpan<byte> data)
    {
        try { return Utf16.GetString(Payload(data)); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("字符串包含无效的 UTF-16LE 序列。", ex); }
    }
}
