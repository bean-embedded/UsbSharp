using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using UsbSharp.Discovery;
using static System.Buffers.Binary.BinaryPrimitives;

if (!OperatingSystem.IsLinux() || Stopwatch.Frequency != 1_000_000_000 ||
    args.Length != 6 || args[0] is not ("can" or "query"))
    throw new ArgumentException("query|can bus address warm hot session");
bool can = args[0] == "can";
var match = UsbDiscovery.Find(0x34b7, 0x6632).Single();
Check(match.DevicePath == $"/dev/bus/usb/{int.Parse(args[1]):D3}/{int.Parse(args[2]):D3}");
await using var device = match.Open();
var endpoints = device.ClaimInterface(can ? (byte)2 : (byte)1).QueryActiveEndpoints();
var input = endpoints.Single(e => e.PipeId == (can ? 0x81 : 0x82));
var output = endpoints.Single(e => e.PipeId == (can ? 1 : 2));
var status = can ? device.ClaimInterface(0).QueryActiveEndpoints().Single(e => e.PipeId == 0x83) : null;
uint cookie = uint.Parse(args[5]);
Check(!can || cookie != 0);
var samples = new long[100000];
var buffers = Enumerable.Range(0, 4).Select(_ => new byte[can ? 4096 : 512]).ToArray();
byte[] request = [0xa5, 6, 0, 0, 0, 0, 0x5a];
WriteUInt16LittleEndian(request.AsSpan(4), Crc(request.AsSpan(1, 3)));
byte[]? reference = null;
var readSlots = buffers.Select(_ => new PipeSlot(device)).ToArray();
var statusSlot = new PipeSlot(device);
var writeSlot = new PipeSlot(device);

#if FIXED_STUDY
var consumer = new Consumer(device);
await consumer.Run(Measure);
#else
await Measure();
#endif

async Task Measure()
{
    for (int pass = 0; pass < 2; pass++)
    {
        int count = int.Parse(args[pass + 3]);
        Check(count > 0 && count <= samples.Length);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        if (can) await Stream(count, token, pass == 0 ? ~cookie : cookie);
        else await Query(count, token);

        // A separate set of silent reads, out of the throughput window.
        using var stop = new CancellationTokenSource();
        var pending = buffers.Take(can ? 4 : 1).Select((b,i) => readSlots[i].Read(input, b, stop.Token)).ToArray();
        await Delay(10, token);
        Check(pending.All(t => !t.IsCompleted));
        long start = Now();
        stop.Cancel();
#if FIXED_STUDY
        if (consumer.Fixed) consumer.Drain(pending);
        else
#endif
            await ((Task)Task.WhenAll(pending.Select(op => op.Task))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        long drainNs = Now() - start;
        Check(pending.All(t => t.IsCompleted));
        foreach (var task in pending)
        {
            try { task.Take(); throw new IOException("Expected cancellation"); }
            catch (OperationCanceledException ex) { Check(ex.CancellationToken == stop.Token); }
        }
        long consumedNs = Now() - start;
        long idleNs = 0, idleWallNs = 0;
        if (pass == 1)
        {
            using var idle = new CancellationTokenSource();
            var silent = readSlots[0].Read(input, buffers[0], idle.Token);
            await Delay(800, token);
            long cpu = Cpu(), wall = Now();
            await Delay(500, token);
            idleWallNs = Now() - wall;
            idleNs = Cpu() - cpu;
            Check(!silent.IsCompleted);
            idle.Cancel();
            try
            {
#if FIXED_STUDY
                if (consumer.Fixed) consumer.Result(silent);
                else
#endif
                    await silent.Task;
                throw new IOException("Silent IN completed");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == idle.Token) { }
        }
        Console.WriteLine(JsonSerializer.Serialize(new { drainNs, consumedNs, pending = pending.Length, canceled = pending.Length,
            late = 0, idleNs, idleWallNs }));
    }
}

Task Delay(int ms, CancellationToken token)
{
#if FIXED_STUDY
    if (consumer.Fixed)
    {
        consumer.Delay(ms);
        token.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
#endif
    return Task.Delay(ms, token);
}

async Task Query(int count, CancellationToken token)
{
    byte[] data = buffers[0];
#if THREAD_PROFILE
    var before = ThreadProfile.Sample();
#endif
    long memory = GC.GetTotalAllocatedBytes(true), cpu = Cpu(), wall = Now();
    for (int i = 0; i < count; i++)
    {
#if FIXED_STUDY
        consumer.CheckThread();
#endif
#if THREAD_PROFILE
        ThreadProfile.MarkCaller();
#endif
        long start = Now();
        var read = readSlots[0].Read(input, data, token);
        var write = writeSlot.Write(output, request, token);
#if FIXED_STUDY
        Check((consumer.Fixed ? consumer.Result(write) : await write.Task) == 7);
#else
        Check(await write.Task == 7);
#endif
#if THREAD_PROFILE
        ThreadProfile.MarkCaller();
#endif
#if FIXED_STUDY
        int n = consumer.Fixed ? consumer.Result(read) : await read.Task;
#else
        int n = await read.Task;
#endif
        samples[i] = Now() - start;
        if (reference is null)
        {
            Check(n == 42 && data[0] == 0xa5 && data[1] == 6 && data[2] == 0 &&
                ReadUInt16LittleEndian(data.AsSpan(3)) == n - 8 && data[n-1] == 0x5a &&
                data.AsSpan(5,6).SequenceEqual("AUD\x02\x00\x01"u8) &&
                Crc(data.AsSpan(1,n-4)) == ReadUInt16LittleEndian(data.AsSpan(n-3)));
            reference = data[..n];
        }
        Check(data.AsSpan(0,n).SequenceEqual(reference));
    }
    long elapsed = Now() - wall, used = Cpu() - cpu, alloc = GC.GetTotalAllocatedBytes(true) - memory;
#if THREAD_PROFILE
    ThreadProfile.End(before);
#endif
    Report(count, count, count, 0, count * 49, count, elapsed, used, alloc);
}

async Task Stream(int count, CancellationToken token, uint tag)
{
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    byte[] packet = new byte[512], batchBuffer = new byte[504], frame = new byte[80];
    var reads = new PipeOperation[4];
    long[] submitted = new long[4];
    int head = 0, issued = 0, seen = 0, batch = 0, rx = 0, tx = 0, reports = 0, bytes = 0, n = 0, tail = 0;
    void Post(int i)
    {
        submitted[i] = Now();
        reads[i] = readSlots[i].Read(input, buffers[i], stop.Token);
    }
    for (int i = 0; i < 4; i++) Post(i);
    var report = statusSlot.Read(status!, packet, stop.Token);
    PipeOperation? write = null;
#if THREAD_PROFILE
    var before = ThreadProfile.Sample();
#endif
    long memory = GC.GetTotalAllocatedBytes(true), cpu = Cpu(), wall = Now();
    while (seen < count || batch != 0)
    {
#if FIXED_STUDY
        consumer.CheckThread();
#endif
#if THREAD_PROFILE
        ThreadProfile.MarkCaller();
#endif
        if (reads[head].IsCompleted)
        {
            int length = reads[head].Take();
            if (length > 0) samples[n++] = Now() - submitted[head];
            bytes += length; rx++;
            var data = buffers[head].AsSpan(0, length);
            while (!data.IsEmpty)
            {
                int part = Math.Min(80 - tail, data.Length);
                data[..part].CopyTo(frame.AsSpan(tail));
                tail += part;
                data = data[part..];
                if (tail < 80) break;
                Check(seen < issued && (ReadUInt32LittleEndian(frame) & ~0x20000000u) == 0x123 &&
                    frame[12] == 1 && (frame[13] & 0xf7) == 0xf5 && ReadUInt16LittleEndian(frame.AsSpan(14)) == 65535 &&
                    ReadUInt32LittleEndian(frame.AsSpan(16)) == tag && ReadInt32LittleEndian(frame.AsSpan(20)) == seen &&
                    !frame.AsSpan(24).ContainsAnyExcept((byte)(seen ^ 0xa5)));
                seen++; tail = 0;
            }
            if (seen < count) Post(head);
            head = (head + 1) % 4;
        }
        if (report.IsCompleted)
        {
            int length = report.Take();
            reports++; bytes += length;
            Check(length == 0 || (length >= 14 && ReadUInt16LittleEndian(packet) == 0x4344 && packet[2] == 2 &&
                ReadUInt16LittleEndian(packet.AsSpan(4)) == length && ReadUInt32LittleEndian(packet.AsSpan(6)) == cookie));
            report = statusSlot.Read(status!, packet, stop.Token);
        }
        if (write is { IsCompleted: true } completed)
        {
            Check(completed.Take() == 72 * batch);
            bytes += 72 * batch; tx++; batch = 0; write = null;
        }
        if (batch == 0 && issued < count && issued - seen <= 7)
        {
            batch = Math.Min(7, count - issued);
            for (int i = 0; i < batch; i++, issued++)
            {
                var p = batchBuffer.AsSpan(i * 72, 72);
                WriteUInt32LittleEndian(p, 0x123);
                WriteUInt32LittleEndian(p[4..], 0xf3);
                WriteUInt32LittleEndian(p[8..], tag);
                WriteInt32LittleEndian(p[12..], issued);
                p[16..].Fill((byte)(issued ^ 0xa5));
            }
            write = writeSlot.Write(output, batchBuffer.AsMemory(0, batch * 72), stop.Token);
        }
        if ((seen < count || batch > 0) && !reads[head].IsCompleted && !report.IsCompleted && write?.IsCompleted != true)
        {
#if FIXED_STUDY
            if (consumer.Fixed) consumer.WaitForAny(reads[head], report, write);
            else
#endif
            {
                if (write is null) await Task.WhenAny(reads[head].Task, report.Task);
                else await Task.WhenAny(reads[head].Task, report.Task, write.Value.Task);
            }
        }
    }
    long elapsed = Now() - wall, used = Cpu() - cpu, alloc = GC.GetTotalAllocatedBytes(true) - memory;
#if THREAD_PROFILE
    ThreadProfile.End(before);
#endif
    Check(issued == count && tail == 0);
    stop.Cancel();
    for (int i = 0; i < 3; i++)
    {
        var remaining = reads[(head+i)%4];
        try
        {
#if FIXED_STUDY
            Check((consumer.Fixed ? consumer.Result(remaining) : await remaining.Task) == 0);
#else
            Check(await remaining.Task == 0);
#endif
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { }
    }
    try
    {
#if FIXED_STUDY
        if (consumer.Fixed) consumer.Result(report);
        else
#endif
            await report.Task;
    }
    catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { }
    Report(count, rx, tx, reports, bytes, n, elapsed, used, alloc);
}

void Report(int count, int rx, int tx, int status, int bytes, int n, long wallNs, long cpuNs, long alloc)
{
    Check(n > 0);
    Array.Sort(samples, 0, n);
    Console.WriteLine(JsonSerializer.Serialize(new { count, rx, tx, status, bytes, samples = n,
#if FIXED_STUDY
        mode = consumer.Mode, tid = consumer.Tid,
#endif
#if THREAD_PROFILE
        profile = ThreadProfile.Result,
#endif
        wallNs, cpuNs, p99Ns = samples[(99*n-1)/100], alloc, threads = Directory.GetDirectories("/proc/self/task").Length }));
}
static ushort Crc(ReadOnlySpan<byte> data)
{
    ushort crc = 0;
    foreach (var b in data)
    {
        crc ^= b;
        for (int i = 0; i < 8; i++) crc = (ushort)((crc >> 1) ^ ((crc & 1) != 0 ? 0xa001 : 0));
    }
    return crc;
}
static void Check(bool ok) { if (!ok) throw new InvalidDataException("Invalid transfer or frame"); }
static long Now() => Stopwatch.GetTimestamp();
static long Cpu()
{
    if (Native.clock_gettime(2, out var t) != 0) throw new IOException("clock_gettime");
    return t.seconds * 1_000_000_000 + t.nanoseconds;
}
internal static class Native
{
    [DllImport("libc")] internal static extern int clock_gettime(int clock, out Timespec time);
    [StructLayout(LayoutKind.Sequential)] internal struct Timespec { public long seconds, nanoseconds; }
}
