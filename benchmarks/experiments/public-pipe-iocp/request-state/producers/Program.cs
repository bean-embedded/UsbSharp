using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Discovery;

if (args is not [var text, var count] || !int.TryParse(text, out int producers) || producers is not (1 or 4) ||
    !int.TryParse(count, out int total) || total < 16 || total % 4 != 0) return 2;
const int depth = 4;
int localDepth = depth / producers;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
await using var device = UsbDeviceEnumerator.Enumerate(0x34b7, 0x6877).Single().Open();
var pipes = device.GetAssociatedInterface(0).QueryEndpoints();
var input = pipes.Single(e => e.PipeId == 0x82);
var output = pipes.Single(e => e.PipeId == 0x02);
byte[] query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
byte[] preflight = new byte[512];
var first = device.ReadAsync(input, preflight, deadline.Token);
if (await device.WriteAsync(output, query, deadline.Token) != query.Length) throw new IOException("Short OUT");
int length = await first;
var expected = preflight[..length];
var firmware = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, expected));
string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(typeof(UsbDevice).Assembly.Location)));
foreach (int queries in new[] { 1024, total })
{
    using var phase = new Barrier(producers + 1);
    var errors = new Exception?[producers];
    var verified = new int[producers];
    var tids = new int[producers];
    var elapsed = new long[queries];
    var buffers = Enumerable.Range(0, depth).Select(_ => new byte[512]).ToArray();
    var starts = new long[depth];
    var reads = new Task<int>[depth];
    Task<int> ignored = new TaskCompletionSource<int>().Task;
    var threads = Enumerable.Range(0, producers).Select(worker => new Thread(() =>
    {
        tids[worker] = Environment.CurrentManagedThreadId;
        try
        {
            for (int batch = 0; batch < queries; batch += depth)
            {
                phase.SignalAndWait(deadline.Token);
                for (int slot = worker * localDepth; slot < (worker + 1) * localDepth; slot++)
                {
                    starts[slot] = Stopwatch.GetTimestamp();
                    reads[slot] = device.ReadAsync(input, buffers[slot], deadline.Token);
                }
                phase.SignalAndWait(deadline.Token);
            }
        }
        catch (Exception error) { errors[worker] = error; deadline.Cancel(); }
    })).ToArray();
    foreach (var thread in threads) thread.Start();
    using var process = Process.GetCurrentProcess();
    var cpu = process.TotalProcessorTime;
    long allocated = GC.GetTotalAllocatedBytes(true);
    long begin = Stopwatch.GetTimestamp();
    try
    {
        for (int batch = 0; batch < queries; batch += depth)
        {
            phase.SignalAndWait(deadline.Token);
            phase.SignalAndWait(deadline.Token);
            for (int i = 0; i < depth; i++)
            {
                if (device.WriteAsync(output, query, deadline.Token).GetAwaiter().GetResult() != query.Length)
                    throw new IOException("Short OUT");
                int slot = Task.WaitAny(reads, deadline.Token);
                int size = reads[slot].GetAwaiter().GetResult();
                if (!buffers[slot].AsSpan(0, size).SequenceEqual(expected)) throw new InvalidDataException("Unexpected GET_VERSION response");
                elapsed[batch + slot] = Stopwatch.GetTimestamp() - starts[slot];
                verified[slot / localDepth]++;
                reads[slot] = ignored;
            }
        }
    }
    catch { deadline.Cancel(); throw; }
    finally { foreach (var thread in threads) thread.Join(); }
    double seconds = Stopwatch.GetElapsedTime(begin).TotalSeconds;
    var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
    var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
    if (errors.OfType<Exception>().FirstOrDefault() is { } failure) throw new IOException("Producer failed", failure);
    if (verified.Sum() != queries || tids.Distinct().Count() != producers) throw new InvalidDataException();
    Array.Sort(elapsed);
    Console.WriteLine(JsonSerializer.Serialize(new { producers, depth, queries, firmware, sha, tids, verified,
        seconds, cpuUs = cpuMs * 1000 / (2 * queries), bytesPerUsb = (double)bytes / (2 * queries),
        qps = queries / seconds, p99Us = elapsed[(int)Math.Ceiling(queries * 0.99) - 1] * 1e6 / Stopwatch.Frequency }));
}
return 0;
