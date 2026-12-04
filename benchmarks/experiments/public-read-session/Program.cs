using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Discovery;

int hotQueries = 2048;
if (args is not ["single" or "session", "1" or "4"] &&
    !(args is ["single" or "session", "1" or "4", "--hot-queries", var hotCount] &&
      int.TryParse(hotCount, out hotQueries) && hotQueries is >= 1 and <= 1_000_000)) return 2;
string mode = args[0];
int depth = int.Parse(args[1]);
byte[] command = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
var info = UsbDeviceEnumerator.Enumerate(0x34b7, 0x6877).Single();
using var process = Process.GetCurrentProcess();
using var assembly = File.OpenRead(typeof(UsbDevice).Assembly.Location);
string sha256 = Convert.ToHexString(SHA256.HashData(assembly));
for (int round = 1; round <= 2; round++)
{
    int exchanges = round == 1 ? 2048 : hotQueries;
    await using var device = info.Open();
    var pipes = device.GetAssociatedInterface(0).QueryEndpoints();
    var input = pipes.Single(e => e.PipeId == 0x82 && e.TransferType == UsbTransferType.Bulk);
    var output = pipes.Single(e => e.PipeId == 0x02 && e.TransferType == UsbTransferType.Bulk);
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    UsbReadSession? reader = mode == "session" ? device.OpenReadSession(input, 512, depth) : null;
    var buffers = Enumerable.Range(0, depth).Select(_ => new byte[512]).ToArray();
    var reads = new Task<int>[depth];
    int head = 0;
    var waitTicks = new long[exchanges];
    var roundTripTicks = new long[exchanges];
    int bytes = 0;
    string? version = null;
    long sumOutTicks = 0;
    long start = Stopwatch.GetTimestamp();
    double cpu = process.TotalProcessorTime.TotalMilliseconds;
    long allocated = GC.GetTotalAllocatedBytes(true);
    double drainMs;
    int validated = 0;
    try
    {
        if (reader is null)
            for (int i = 0; i < depth; i++) reads[i] = device.ReadAsync(input, buffers[i], stop.Token);
        while (validated < exchanges)
        {
            // 单笔模式的 IN 已挂起。会话模式领取队首，首次领取也启动预读。
            ValueTask<UsbReadBlock> next = reader?.ReadAsync(stop.Token) ?? default;
            long begin = Stopwatch.GetTimestamp();
            if (await device.WriteAsync(output, command, stop.Token) != command.Length) throw new IOException("GET_VERSION 短写。");
            long readBegin = Stopwatch.GetTimestamp();
            if (reader is null)
            {
                int count = await reads[head];
                waitTicks[validated] = Stopwatch.GetTimestamp() - readBegin;
                Accept(buffers[head].AsSpan(0, count));
                reads[head] = device.ReadAsync(input, buffers[head], stop.Token);
                head = (head + 1) % depth;
            }
            else
            {
                using var block = await next;
                waitTicks[validated] = Stopwatch.GetTimestamp() - readBegin;
                Accept(block.Data.Span);
            }
            roundTripTicks[validated++] = Stopwatch.GetTimestamp() - begin;
            sumOutTicks += readBegin - begin;
        }
        void Accept(ReadOnlySpan<byte> reply)
        {
            var payload = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, reply);
            if (payload.Length < 6 || !payload[..3].SequenceEqual("AUS"u8)) throw new InvalidDataException();
            version ??= Usb2CanFdProtocol.DescribeVersion(payload);
            bytes += reply.Length;
        }
    }
    finally
    {
        long end = Stopwatch.GetTimestamp();
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        cpu = process.TotalProcessorTime.TotalMilliseconds - cpu;
        long close = Stopwatch.GetTimestamp();
        stop.Cancel();
        if (reader is not null) await reader.DisposeAsync();
        else foreach (var read in reads) if (read is not null) try {await read;} catch (OperationCanceledException) { }
        drainMs = Stopwatch.GetElapsedTime(close).TotalMilliseconds;
        if (validated == exchanges)
        {
            Array.Sort(waitTicks);
            Array.Sort(roundTripTicks);
            Console.WriteLine(JsonSerializer.Serialize(new {mode,depth,round,validated,bytes,version,sha256,
                windowTicks = end - start, frequency = Stopwatch.Frequency,
                sumRoundTripTicks = roundTripTicks.Sum(), sumWaitTicks = waitTicks.Sum(), sumOutTicks,
                exchangesPerSecond = validated / Stopwatch.GetElapsedTime(start,end).TotalSeconds,
                bytesPerExchange = (double)allocated / validated, cpuMsPer10000 = cpu * 10000 / validated,
                roundTripP99Ms = roundTripTicks[(int)Math.Ceiling(validated*.99)-1] * 1000.0 / Stopwatch.Frequency,
                readP99Ms = waitTicks[(int)Math.Ceiling(validated*.99)-1] * 1000.0 / Stopwatch.Frequency, drainMs}));
        }
    }
    await Task.Delay(100);
}
return 0;
