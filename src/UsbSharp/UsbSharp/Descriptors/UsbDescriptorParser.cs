using System.Buffers.Binary;

namespace UsbSharp.Descriptors;

internal static class UsbDescriptorParser
{
    internal const byte ConfigurationType = 2;
    private const int ConfigurationHeaderLength = 9;

    // 仅校验结构边界；接口数量、端点归属和 class/vendor 协议语义由后续解析层处理。
    internal static void ValidateConfiguration(ReadOnlySpan<byte> data)
    {
        if (data.Length < ConfigurationHeaderLength || data[0] != ConfigurationHeaderLength ||
            data[1] != ConfigurationType)
            throw new InvalidDataException("配置描述符头部缺失或无效。");

        int totalLength = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (totalLength != data.Length)
            throw new InvalidDataException("配置 wTotalLength 与实际返回长度不一致。");

        for (int offset = ConfigurationHeaderLength; offset < data.Length;)
        {
            int remaining = data.Length - offset;
            if (remaining < 2)
                throw new InvalidDataException("描述符链尾部缺少长度或类型字段。");

            int length = data[offset];
            int minimumLength = data[offset + 1] switch
            {
                4 => 9, // USB_INTERFACE_DESCRIPTOR
                5 => 7, // USB_ENDPOINT_DESCRIPTOR；音频类可以在此基础上扩展。
                11 => 8, // USB_INTERFACE_ASSOCIATION_DESCRIPTOR
                _ => 2 // 保留未知类型，至少需要 bLength 和 bDescriptorType。
            };
            if (length < minimumLength || length > remaining)
                throw new InvalidDataException($"偏移 {offset} 的描述符长度无效或数据被截断。");
            offset += length;
        }
    }
}
