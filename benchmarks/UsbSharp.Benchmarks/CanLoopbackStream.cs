using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

internal static class CanLoopbackStream
{
    internal const int TxSize = 72, RxSize = 80;
    private const uint TestId = 0x123;
    private static ReadOnlySpan<byte> DlcLengths => [0, 1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 20, 24, 32, 48, 64];

    internal static void Encode(Span<byte> frame, uint cookie, int sequence)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(frame, TestId);
        frame[4] = 0xF3; // DLC 15，CAN FD + BRS。
        frame.Slice(5, 3).Clear(); // CAN0，echo_id=0。
        BinaryPrimitives.WriteUInt32LittleEndian(frame[8..], cookie);
        BinaryPrimitives.WriteInt32LittleEndian(frame[12..], sequence);
        frame.Slice(16, 56).Fill((byte)(sequence ^ 0xA5));
    }

    internal sealed class Receiver(uint cookie)
    {
        private readonly HashSet<int> _seen = new();
        internal int HighestSequence = -1;
        private readonly byte[] _tail = new byte[RxSize];
        internal int TailLength { get; private set; }
        internal int Frames => _seen.Count;
        internal int Duplicates, Echoes;
        internal long WireBytes;

        internal void Accept(ReadOnlySpan<byte> data, int issued)
        {
            WireBytes += data.Length;
            while (!data.IsEmpty)
            {
                if (TailLength != 0 || data.Length < 16 || data.Length < RecordLength(data))
                {
                    int need = TailLength < 16 ? 16 - TailLength : RecordLength(_tail) - TailLength;
                    int copy = Math.Min(need, data.Length);
                    data[..copy].CopyTo(_tail.AsSpan(TailLength));
                    TailLength += copy;
                    data = data[copy..];
                    if (TailLength >= 16 && TailLength == RecordLength(_tail))
                    {
                        Record(_tail.AsSpan(0, TailLength), issued);
                        TailLength = 0;
                    }
                    continue;
                }
                int size = RecordLength(data);
                Record(data[..size], issued);
                data = data[size..];
            }
        }

        private static int RecordLength(ReadOnlySpan<byte> data) => (data[13] & 2) != 0 ? 16 : 16 + DlcLengths[data[13] >> 4];

        private void Record(ReadOnlySpan<byte> data, int issued)
        {
            byte flags = data[13];
            bool echo = (flags & 2) != 0;
            int length = data.Length;
            if (echo) Echoes++;
            else if (length == RxSize && (flags & 5) == 5 && data[12] == 0 &&
                (BinaryPrimitives.ReadUInt32LittleEndian(data) & ~0x20000000u) == TestId &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) == cookie)
            {
                int seq = BinaryPrimitives.ReadInt32LittleEndian(data[20..]);
                if ((uint)seq >= (uint)issued || BinaryPrimitives.ReadUInt16LittleEndian(data[14..]) != ushort.MaxValue ||
                    data.Slice(24, 56).ContainsAnyExcept((byte)(seq ^ 0xA5)))
                    throw new InvalidDataException("回环 RX 的序号、echo_id 或载荷不匹配。");
                if (!_seen.Add(seq)) Duplicates++;
                HighestSequence = Math.Max(HighestSequence, seq);
            }
        }
    }

    internal static async Task MeasureAsync(UsbDevice device, UsbEndpoint tx, UsbEndpoint rx, UsbEndpoint status,
        CanCredits credit, int seconds, int window, CancellationToken token)
    {
        byte[] outBuffer = new byte[7 * TxSize], inBuffer = new byte[4096], statusBuffer = new byte[512];
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        // 单个协调循环拥有计数、credit 及三个缓冲区。每条管道最多挂一笔 I/O。
        Task<int>? read = null, update = null, write = null;
        int issued = 0, confirmed = 0, batch = 0;
        var receiver = new Receiver(credit.Session);
        long inWindow = 0;
        int framesInWindow = 0, txInWindow = 0;
        bool stopping = false;
        try
        {
            read = device.ReadAsync(rx, inBuffer, stop.Token);
            update = device.ReadAsync(status, statusBuffer, stop.Token);
            async Task NextReport()
            {
                int previous = credit.Reports;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                while (credit.Reports == previous)
                {
                    int count;
                    try { count = await update.WaitAsync(timeout.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    { throw new TimeoutException("等待周期统计超时。"); }
                    if (count > 0) credit.Accept(statusBuffer.AsSpan(0, count));
                    update = device.ReadAsync(status, statusBuffer, stop.Token);
                }
            }
            await NextReport();
            var before = credit.Counters;
            var clock = Stopwatch.StartNew();
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task alarm = Task.Delay(TimeSpan.FromSeconds(seconds), timer.Token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!stopping && clock.Elapsed.TotalSeconds >= seconds)
                {
                    stopping = true;
                    inWindow = receiver.WireBytes;
                    framesInWindow = receiver.Frames;
                    txInWindow = confirmed;
                    alarm = Task.Delay(TimeSpan.FromSeconds(3), timer.Token);
                }
                if (stopping && (write is null && receiver.Frames == issued || alarm.IsCompleted)) break;
                if (read.IsCompleted)
                {
                    int n = await read;
                    receiver.Accept(inBuffer.AsSpan(0, n), issued);
                    read = device.ReadAsync(rx, inBuffer, stop.Token);
                }
                if (update.IsCompleted)
                {
                    int n = await update;
                    if (n > 0) credit.Accept(statusBuffer.AsSpan(0, n));
                    update = device.ReadAsync(status, statusBuffer, stop.Token);
                }
                if (write?.IsCompleted == true)
                {
                    if (await write != batch * TxSize) throw new IOException("0x01 短写，本批发送状态不确定。");
                    confirmed += batch;
                    write = null;
                }
                if (!stopping && write is null && credit.Available > 0)
                {
                    // 第一帧单独确认外部回环正常，然后才开始持续下发。
                    int room = window - (issued - 1 - receiver.HighestSequence);
                    batch = issued == 0 ? 1 : Math.Min(room, Math.Min(7, credit.Available));
                    if (batch > 0 && (issued == 0 || receiver.Frames > 0))
                    {
                        credit.Reserve(batch);
                        for (int i = 0; i < batch; i++) Encode(outBuffer.AsSpan(i * TxSize, TxSize), credit.Session, issued++);
                        write = device.WriteAsync(tx, outBuffer.AsMemory(0, batch * TxSize), stop.Token);
                    }
                }
                if (stopping && write is null && receiver.Frames == issued) break;
                if (write is null) await Task.WhenAny(read, update, alarm);
                else await Task.WhenAny(read, update, write, alarm);
            }
            // 等 OUT 终态后再归还缓冲区。超时视为失败，不能将提交数直接当作发送成功数。
            if (write is not null) throw new TimeoutException("测量结束后 OUT 仍未完成。");
            timer.Cancel();
            await NextReport();
            Console.WriteLine(JsonSerializer.Serialize(new { Seconds = seconds, Window = window, Board = credit.Counters.Since(before), TxConfirmed = confirmed,
                RxVerified = receiver.Frames, Missing = confirmed - receiver.Frames, receiver.Duplicates, receiver.Echoes,
                FramesPerSecond = (double)framesInWindow / seconds, UsbInBytes = inWindow,
                UsbOutBytes = (long)txInWindow * TxSize, UsbInMiBps = inWindow / (seconds * 1048576.0),
                UsbOutMiBps = (long)txInWindow * TxSize / (seconds * 1048576.0),
                CanPayloadMiBps = (long)framesInWindow * 64 / (seconds * 1048576.0) }));
            if (receiver.Frames == 0 || receiver.Frames != confirmed || receiver.Duplicates != 0 || receiver.TailLength != 0)
                throw new IOException("外部回环发送与回读帧不一致。");
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(new[] { read, update, write }.OfType<Task<int>>()); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }
}
