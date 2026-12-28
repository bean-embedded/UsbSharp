using System.Buffers.Binary;
using System.Text;

internal static class Usb2CanFdProtocol
{
    internal const byte GetVersion = 6;
    internal const byte GetModuleInfo = 22;
    internal const int MaxReplySize = 512;

    internal static byte[] BuildQuery(byte command) => BuildRequest(command, []);

    internal static byte[] BuildRequest(byte command, ReadOnlySpan<byte> payload)
    {
        ushort size = checked((ushort)payload.Length);
        var frame = new byte[7 + size];
        frame[0] = 0xA5;
        frame[1] = command;
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(2), size);
        payload.CopyTo(frame.AsSpan(4));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4 + size), Crc16Arc(frame.AsSpan(1, 3 + size)));
        frame[^1] = 0x5A;
        return frame;
    }

    internal static ReadOnlySpan<byte> ParseReply(byte command, ReadOnlySpan<byte> frame)
    {
        // 应答比请求多一个 ACK 字节。只接收本次 Read 实际返回的字节。
        if (frame.Length < 8 || frame[0] != 0xA5 || frame[^1] != 0x5A)
            throw new InvalidDataException("应答帧不完整或帧头尾无效。");
        int length = BinaryPrimitives.ReadUInt16LittleEndian(frame[3..]);
        if (frame.Length != 8 + length)
            throw new InvalidDataException($"应答声明载荷 {length} B，实收整帧 {frame.Length} B。");
        if (Crc16Arc(frame[1..^3]) != BinaryPrimitives.ReadUInt16LittleEndian(frame[^3..]))
            throw new InvalidDataException("应答 CRC-16/ARC 不匹配。");
        if (frame[1] != command)
            throw new InvalidDataException($"预期命令 {command}，收到 {frame[1]}。");
        if (frame[2] != 0)
            throw new InvalidDataException($"模块拒绝命令 {command}，ACK={frame[2]}。");
        return frame.Slice(5, length);
    }

    internal static string DescribeVersion(ReadOnlySpan<byte> data) => DescribeVersion(data, 0x6877);

    internal static string DescribeVersion(ReadOnlySpan<byte> data, ushort product)
    {
        ReadOnlySpan<byte> model = product switch
        {
            0x6877 => "AUS"u8,
            0x6632 => "AUD"u8,
            _ => throw new ArgumentOutOfRangeException(nameof(product))
        };
        if (data.Length < 6 || !data[..3].SequenceEqual(model))
            throw new InvalidDataException($"版本应答缺少 {Encoding.ASCII.GetString(model)} 型号或三字节版本号。");
        string version = $"{Encoding.ASCII.GetString(model)} {data[3]}.{data[4]}.{data[5]}";
        return data.Length == 6 ? version : $"{version} ({Encoding.ASCII.GetString(data[6..])})";
    }

    internal static string DescribeModule(ReadOnlySpan<byte> data)
    {
        // 接下来是两组各 32 B 的位定时范围。本测试只读取公共头部。
        if (data.Length != 71 || data[0] != 1)
            throw new InvalidDataException("单通道 AUS 的能力应答应为 71 B 且通道数为 1。");
        ushort capabilities = BinaryPrimitives.ReadUInt16LittleEndian(data[1..]);
        uint clock = BinaryPrimitives.ReadUInt32LittleEndian(data[3..]);
        if (clock == 0)
            throw new InvalidDataException("模块报告的 CAN 时钟为零。");
        return $"通道={data[0]}，能力位=0x{capabilities:X4}，CAN 时钟={clock} Hz";
    }

    private static ushort Crc16Arc(ReadOnlySpan<byte> bytes)
    {
        ushort crc = 0;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (ushort)((crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1);
        }
        return crc;
    }
}
