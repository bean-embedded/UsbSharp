using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Discovery;

// Only the DM-USB2CANFD-S command interface. Never open the CAN data pipes.
if (!OperatingSystem.IsWindows() || args is not ["6877"]) return 2;
AppContext.SetSwitch("UsbSharp.WinUsb.UseThreadPoolIo", true);
#if WINDOWS
// Compiled once against preview.5. Run this exact caller with both Windows assets.
await using var device = UsbDeviceEnumerator.Enumerate(0x34b7, 0x6877).Single().Open();
var endpoints = device.GetAssociatedInterface(0).QueryEndpoints();
#else
await using var device = UsbDiscovery.Find(0x34b7, 0x6877).Single().Open();
var endpoints = device.ClaimInterface(1).QueryActiveEndpoints();
#endif
const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
object engine = typeof(UsbDevice).GetField("windows", flags)?.GetValue(device) ?? device;
if (engine.GetType().GetProperty("UsesThreadPoolIo", flags)?.GetValue(engine) is not true)
    throw new InvalidOperationException("Expected IOCP.");
var input = endpoints.Single(e => e.PipeId == 0x82);
var output = endpoints.Single(e => e.PipeId == 0x02);
byte[] query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
byte[] expected = new byte[512];
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
CancellationToken token = deadline.Token;
var initial = device.ReadAsync(input, expected, token);
if (await device.WriteAsync(output, query, token) != query.Length) throw new IOException("Short initial OUT");
int size = await initial;
string firmware = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, expected.AsSpan(0, size)));
using var process = Process.GetCurrentProcess();
await Measure(4096);
await Measure(32768);
return 0;

async Task Measure(int count)
{
    byte[] receive = new byte[512];
    long[] ticks = new long[count];
    var cpu = process.TotalProcessorTime;
    long allocated = GC.GetTotalAllocatedBytes(true);
    long start = Stopwatch.GetTimestamp();
    for (int i = 0; i < count; ++i)
    {
        long begin = Stopwatch.GetTimestamp();
        var pending = device.ReadAsync(input, receive, token);
        if (await device.WriteAsync(output, query, token) != query.Length) throw new IOException("Short OUT");
        int length = await pending;
        ticks[i] = Stopwatch.GetTimestamp() - begin;
        if (!receive.AsSpan(0, length).SequenceEqual(expected.AsSpan(0, size)))
            throw new InvalidDataException("Changed GET_VERSION reply.");
    }
    double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
    long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
    double cpuUs = (process.TotalProcessorTime - cpu).TotalMicroseconds;
    Array.Sort(ticks);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        count, firmware, seconds, bytes, cpuUs,
        p99Us = ticks[(int)Math.Ceiling(count * 0.99) - 1] * 1e6 / Stopwatch.Frequency
    }));
}
