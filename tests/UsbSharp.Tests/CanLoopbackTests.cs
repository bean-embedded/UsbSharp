using System.Buffers.Binary;
using UsbSharp.Benchmarks;

internal static class CanLoopbackTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Loopback: 分片普通 RX、无载荷 echo 和重复序号", MixedFrames),
        ("Loopback: 仅应用当前会话增量，支持跳号与序列回绕", CreditSequence),
    ];

    private static void MixedFrames()
    {
        const uint cookie = 0xDEADBEEF;
        var receiver = new CanLoopbackStream.Receiver(cookie);
        byte[] tx = new byte[72];
        CanLoopbackStream.Encode(tx, cookie, 3);
        Check.Equal("23010000F3000000EFBEADDE03000000", Convert.ToHexString(tx.AsSpan(0, 16)));
        byte[] rx = new byte[80], echo = new byte[16];
        tx.AsSpan(0, 4).CopyTo(rx);
        rx[13] = 0xF5; rx[14] = rx[15] = 0xFF;
        tx.AsSpan(8).CopyTo(rx.AsSpan(16));
        echo[13] = 0xFF;
        byte[] stream = [..echo, ..rx, ..rx];
        foreach (byte b in stream) receiver.Accept([b], 4);
        Check.Equal(1, receiver.Frames);
        Check.Equal(1, receiver.Duplicates);
        Check.Equal(1, receiver.Echoes);
        Check.Equal(0, receiver.TailLength);
        Check.Equal(176L, receiver.WireBytes);
        rx[^1]++;
        Check.Throws<InvalidDataException>(() => receiver.Accept(rx, 4));
    }

    private static void CreditSequence()
    {
        byte[] sync = Convert.FromHexString("34120000FEFFFFFF01006000000000006000");
        var c = CanCredits.FromReply(sync, 0x1234);
        c.Reserve(50);
        byte[] status = Convert.FromHexString("44430201160034120000FEFFFFFF0100040007000000");
        c.Accept(status);
        c.Accept(status);
        Check.Equal(53, c.Available);
        BinaryPrimitives.WriteUInt32LittleEndian(status.AsSpan(10), 1);
        status[6]++;
        c.Accept(status);
        Check.Equal(53, c.Available);
        status[6]--;
        status[3] = 2;
        Check.Throws<InvalidDataException>(() => c.Accept(status));
        status[3] = 1;
        c.Accept(status);
        Check.Equal(60, c.Available);
    }
}
