using System.Buffers.Binary;

namespace UsbSharp.Benchmarks;

internal sealed class CanCredits
{
    internal uint Session { get; private init; }
    internal int Available { get; private set; }
    internal int Capacity { get; private init; }
    internal bool? Enabled { get; private set; }
    [method: System.Text.Json.Serialization.JsonConstructor]
    internal readonly record struct Stats(uint Admitted, uint Completed, uint TxDropped, uint Failed, uint Received, uint RxDropped)
    {
        internal Stats Since(Stats before) => new(unchecked(Admitted - before.Admitted), unchecked(Completed - before.Completed),
            unchecked(TxDropped - before.TxDropped), unchecked(Failed - before.Failed), unchecked(Received - before.Received),
            unchecked(RxDropped - before.RxDropped));
    }
    internal Stats Counters { get; private set; }
    internal int Reports { get; private set; }
    private uint _nextSequence;

    internal static CanCredits FromReply(ReadOnlySpan<byte> data, uint session)
    {
        if (data.Length != 18 || U32(data) != session || U16(data[8..]) != 1 || data[12] != 0)
            throw new InvalidDataException("credit 同步应答的会话或通道不匹配。");
        int capacity = U16(data[10..]), available = U16(data[16..]);
        if (capacity == 0 || available > capacity || data[13] != 0 || U16(data[14..]) != 0)
            throw new IOException("credit 同步时通道未排空或窗口无效。");
        return new() { Session = session, Capacity = capacity, Available = available, _nextSequence = U32(data[4..]) };
    }

    internal void Reserve(int count)
    {
        if (count < 1 || count > Available) throw new InvalidOperationException("发送额度不足。");
        Available -= count;
    }

    internal void Accept(ReadOnlySpan<byte> data)
    {
        if (data.Length < 14 || U16(data) != 0x4344 || data[2] != 2 || U16(data[4..]) != data.Length)
        {
            string declared = data.Length >= 6 ? U16(data[4..]).ToString() : "未知";
            throw new InvalidDataException($"0x83 状态包头或长度无效，实收 {data.Length} B，声明 {declared} B。" +
                $"当前会话 0x{Session:X8}，下一序号 0x{_nextSequence:X8}，数据 {Convert.ToHexString(data)}。");
        }
        uint sequence = U32(data[10..]);
        if (U32(data[6..]) != Session || unchecked((int)(sequence - _nextSequence)) < 0) return;
        var packet = data;
        int records = data[3], delta = 0;
        bool? enabled = Enabled;
        Stats? stats = null;
        data = data[14..];
        for (int i = 0; i < records; i++)
        {
            if (data.Length < 4) throw new InvalidDataException("0x83 记录头被截断。");
            int length = U16(data[2..]);
            if (length > data.Length - 4) throw new InvalidDataException("0x83 记录载荷被截断。");
            if (data[1] == 0 && data[0] == 1 && length == 4) delta += U16(data[4..]);
            else if (data[1] == 0 && data[0] == 2 && length == 30)
            {
                var fields = data[4..];
                enabled = fields[28] != 0;
                stats = new(U32(fields), U32(fields[4..]), U32(fields[8..]), U32(fields[12..]), U32(fields[16..]), U32(fields[20..]));
            }
            else if (data[1] == 0 && data[0] is 1 or 2) throw new InvalidDataException("0x83 已知记录长度无效。");
            data = data[(4 + length)..];
        }
        if (!data.IsEmpty)
            throw new InvalidDataException($"0x83 解析 {records} 条记录后剩余 {data.Length} B，数据 {Convert.ToHexString(packet)}。");
        if (delta > Capacity - Available)
            throw new InvalidDataException($"0x83 额度超限，可用 {Available}，回补 {delta}，容量 {Capacity}，" +
                $"下一序号 0x{_nextSequence:X8}，收到 0x{sequence:X8}，数据 {Convert.ToHexString(packet)}。");
        _nextSequence = unchecked(sequence + 1);
        Available += delta;
        Enabled = enabled;
        if (stats.HasValue) { Counters = stats.Value; Reports++; }
    }

    private static ushort U16(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt16LittleEndian(s);
    private static uint U32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);
}
