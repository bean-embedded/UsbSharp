using System.Buffers.Binary;
using System.Threading.Channels;
using UsbSharp.Benchmarks;

internal static class LatencyWindowTest
{
    internal static async Task RunAsync()
    {
        foreach (int wait in new[] { 30, 350 })
        {
            const uint session = 123;
            var sync = new byte[18];
            BinaryPrimitives.WriteUInt32LittleEndian(sync, session);
            sync[8] = sync[10] = sync[16] = 1;
            var credit = CanCredits.FromReply(sync, session);
            var rx = Channel.CreateUnbounded<byte[]>();
            int writes = 0, reports = 0;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            async Task<int> Bulk(byte ep, Memory<byte> block, CancellationToken token)
            {
                if (ep == 0x81)
                {
                    var data = await rx.Reader.ReadAsync(token);
                    data.AsMemory().CopyTo(block);
                    return data.Length;
                }
                if (ep == 0x83)
                {
                    int report = Interlocked.Increment(ref reports);
                    await Task.Delay(report == 1 ? wait : 25, token);
                    var data = block.Span[..48];
                    data.Clear();
                    BinaryPrimitives.WriteUInt16LittleEndian(data, 0x4344);
                    data[2]=2; data[3]=1; data[4]=48;
                    BinaryPrimitives.WriteUInt32LittleEndian(data[6..], session);
                    BinaryPrimitives.WriteUInt32LittleEndian(data[10..], (uint)report);
                    data[14]=2; data[16]=30;
                    var issued = (byte)Volatile.Read(ref writes);
                    data[18]=data[22]=data[34]=issued;
                    return data.Length;
                }
                if (ep != 0x01 || block.Length != 72) throw new InvalidOperationException();
                var frame = new byte[80];
                block.Span[..4].CopyTo(frame); frame[13] = 0xf5; frame[14] = frame[15] = 0xff;
                block.Span[8..].CopyTo(frame.AsSpan(16));
                Interlocked.Increment(ref writes);
                rx.Writer.TryWrite(frame);
                return block.Length;
            }
            var result = await CanLoopbackStream.MeasureAsync(Bulk,"test",false,credit,1,1,new CanWorkload("review",80_000_000,new string('0',44)),stop.Token);
            Check.Equal(1, result.RxVerified);
            Check.Equal(0, result.RxLatencySamples);
            Check.Equal(null, result.RxMeanMilliseconds);
        }
    }
}