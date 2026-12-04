using System.Buffers.Binary;

namespace UsbSharp.Descriptors;

/// <summary>配置描述符树。Raw 保留原始顺序、未知类型以及各描述符的扩展字节。</summary>
public sealed record UsbConfigurationDescriptor(byte ConfigurationValue, byte StringIndex, byte Attributes, byte MaxPower,
    IReadOnlyList<UsbInterfaceGroup> Interfaces, IReadOnlyList<ReadOnlyMemory<byte>> ExtraDescriptors, ReadOnlyMemory<byte> Raw)
{
    /// <summary>从一个完整配置描述符建立独立快照。格式或归属错误抛出 InvalidDataException。</summary>
    public static UsbConfigurationDescriptor Parse(ReadOnlySpan<byte> bytes)
    {
        UsbDescriptorParser.ValidateConfiguration(bytes);
        byte[] raw = bytes.ToArray();
        List<ReadOnlyMemory<byte>> extras = [];
        var settings = new Dictionary<byte, List<UsbAlternateDescriptor>>();
        List<ReadOnlyMemory<byte>> currentExtras = extras;
        List<UsbEndpointDescriptor>? endpoints = null;
        int expectedEndpoints = 0;
        for (int offset = 9; offset < raw.Length; offset += raw[offset])
        {
            ReadOnlyMemory<byte> part = raw.AsMemory(offset, raw[offset]);
            var data = part.Span;
            switch (data[1])
            {
                case 11: // IAD 属于配置层。
                    EndSetting();
                    currentExtras = extras;
                    extras.Add(part);
                    break;
                case 4:
                    EndSetting();
                    byte number = data[2], alternate = data[3];
                    if (!settings.TryGetValue(number, out var group)) settings.Add(number, group = []);
                    if (group.Any(s => s.AlternateSetting == alternate)) throw new InvalidDataException("接口备用设置重复。");
                    endpoints = [];
                    expectedEndpoints = data[4];
                    currentExtras = [];
                    group.Add(new(alternate, data[5], data[6], data[7], data[8], endpoints.AsReadOnly(), currentExtras.AsReadOnly(), part));
                    break;
                case 5:
                    if (endpoints is null) throw new InvalidDataException("端点之前缺少接口描述符。");
                    byte address = data[2];
                    if (endpoints.Any(e => e.Address == address)) throw new InvalidDataException("同一备用设置的端点地址重复。");
                    currentExtras = [];
                    endpoints.Add(new(address, data[3], BinaryPrimitives.ReadUInt16LittleEndian(data[4..]), data[6], currentExtras.AsReadOnly(), part));
                    break;
                case 0x30:
                    if (endpoints is not { Count: > 0 } || currentExtras.Count != 0 || data.Length != 6 || endpoints[^1].Companion is not null)
                        throw new InvalidDataException("SuperSpeed 伴随描述符格式或位置无效。");
                    endpoints[^1] = endpoints[^1] with { Companion = new(data[2], data[3], BinaryPrimitives.ReadUInt16LittleEndian(data[4..])) };
                    break;
                default: currentExtras.Add(part); break;
            }
        }
        EndSetting();
        if (settings.Count != raw[4]) throw new InvalidDataException("配置声明的接口数量与实际不符。");
        var groups = settings.Select(g => new UsbInterfaceGroup(g.Key, g.Value.AsReadOnly())).ToArray();
        return new(raw[5], raw[6], raw[7], raw[8], Array.AsReadOnly(groups), extras.AsReadOnly(), raw);

        void EndSetting()
        {
            if (endpoints is not null && endpoints.Count != expectedEndpoints) throw new InvalidDataException("接口声明的端点数量与实际不符。");
            endpoints = null;
        }
    }
}

/// <summary>同一 bInterfaceNumber 的所有备用设置。</summary>
public sealed record UsbInterfaceGroup(byte InterfaceNumber, IReadOnlyList<UsbAlternateDescriptor> AlternateSettings);
/// <summary>一个备用设置的接口描述符及其端点。</summary>
public sealed record UsbAlternateDescriptor(byte AlternateSetting, byte InterfaceClass, byte InterfaceSubClass,
    byte InterfaceProtocol, byte StringIndex, IReadOnlyList<UsbEndpointDescriptor> Endpoints,
    IReadOnlyList<ReadOnlyMemory<byte>> ExtraDescriptors, ReadOnlyMemory<byte> Raw);
/// <summary>用于描述设备能力的端点快照。Raw 包含音频等扩展字段。</summary>
public sealed record UsbEndpointDescriptor(byte Address, byte Attributes, ushort MaxPacketSize, byte Interval,
    IReadOnlyList<ReadOnlyMemory<byte>> ExtraDescriptors, ReadOnlyMemory<byte> Raw)
{
    /// <summary>可选的 SuperSpeed 端点伴随描述符。</summary>
    public UsbSuperSpeedCompanion? Companion { get; init; }
}
/// <summary>SuperSpeed 端点伴随描述符的原始字段。</summary>
public sealed record UsbSuperSpeedCompanion(byte MaxBurst, byte Attributes, ushort BytesPerInterval);

/// <summary>Binary Object Store，保留每个设备能力描述符的类型和原始内容。</summary>
public sealed record UsbBosDescriptor(IReadOnlyList<UsbDeviceCapability> Capabilities)
{
    /// <summary>解析完整 BOS，校验总长度、设备能力类型和条目数量。</summary>
    public static UsbBosDescriptor Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 5 || bytes[0] != 5 || bytes[1] != 15 || BinaryPrimitives.ReadUInt16LittleEndian(bytes[2..]) != bytes.Length)
            throw new InvalidDataException("BOS 描述符头部无效。");
        List<UsbDeviceCapability> items = [];
        for (int i = 5; i < bytes.Length; i += bytes[i])
        {
            var tail = bytes[i..];
            if (tail.Length < 3 || tail[0] < 3 || tail[0] > tail.Length || tail[1] != 16)
                throw new InvalidDataException("BOS 设备能力描述符无效。");
            int expectedLength = tail[2] switch { 2 => 7, 3 => 10, 4 => 20, _ => tail[0] };
            if (tail[0] != expectedLength) throw new InvalidDataException("标准 BOS 能力长度无效。");
            items.Add(new(tail[2], tail[..tail[0]].ToArray()));
        }
        if (items.Count != bytes[4]) throw new InvalidDataException("BOS 设备能力数量不符。");
        return new(items.AsReadOnly());
    }
}
/// <summary>USB 设备能力。CapabilityType 对应 bDevCapabilityType，Raw 包括描述符头。</summary>
public sealed class UsbDeviceCapability
{
    internal UsbDeviceCapability(byte type, byte[] raw) => (CapabilityType, Raw) = (type, raw);
    /// <summary>设备报告的 bDevCapabilityType。</summary>
    public byte CapabilityType { get; }
    /// <summary>完整设备能力描述符，包含头部。</summary>
    public ReadOnlyMemory<byte> Raw { get; }
    /// <summary>USB 2.0 Extension 的 bmAttributes，仅对此能力返回值。</summary>
    public uint? Usb20ExtensionAttributes => CapabilityType == 2 ? BinaryPrimitives.ReadUInt32LittleEndian(Raw.Span[3..]) : null;
    /// <summary>SuperSpeed USB 能力的受支持速度位图、节能退出延迟等字段。</summary>
    public UsbSuperSpeedCapability? SuperSpeed => CapabilityType == 3 ? new(Raw.Span[3],
        BinaryPrimitives.ReadUInt16LittleEndian(Raw.Span[4..]), Raw.Span[6], Raw.Span[7],
        BinaryPrimitives.ReadUInt16LittleEndian(Raw.Span[8..])) : null;
    /// <summary>Container ID 能力中声明的 UUID。</summary>
    public Guid? ContainerId => CapabilityType == 4 ? new Guid(Raw.Span[4..20]) : null;
}
/// <summary>SuperSpeed USB 能力描述符中的原始字段。</summary>
public sealed record UsbSuperSpeedCapability(byte Attributes, ushort SupportedSpeeds, byte FunctionalitySupport,
    byte U1DeviceExitLatency, ushort U2DeviceExitLatency);
