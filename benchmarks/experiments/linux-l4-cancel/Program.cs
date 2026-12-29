using System.Diagnostics;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Discovery;

if (!OperatingSystem.IsLinux() || args.Length != 2 || args[1] is not ("1" or "4") ||
    Stopwatch.Frequency != 1_000_000_000) return 2;
var match = UsbDiscovery.Find(0x34b7, 0x6632).Single();
if (match.DevicePath != args[0]) throw new IOException("Device moved");
await using var device = match.Open();
int depth = int.Parse(args[1]);
var pipe = device.ClaimInterface(depth == 1 ? (byte)1 : (byte)2).QueryActiveEndpoints()
    .Single(e => e.PipeId == (depth == 1 ? 0x82 : 0x81));
var data = Enumerable.Range(0, depth).Select(_ => new byte[depth == 1 ? 512 : 4096]).ToArray();
var tasks = new PipeOperation[depth];
var slots = data.Select(_ => new PipeSlot(device)).ToArray();
byte[] configuration = new byte[1];
using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(25));
long[] elapsed = new long[128];
long[] consumed = new long[elapsed.Length];
#if FIXED_STUDY
var consumer = new Consumer(device);
await consumer.Run(Measure);
Console.WriteLine(JsonSerializer.Serialize(new { depth, warmup = 16, ns = elapsed, consumed, mode = consumer.Mode, tid = consumer.Tid }));
#else
await Measure();
Console.WriteLine(JsonSerializer.Serialize(new { depth, warmup = 16, ns = elapsed }));
#endif
return 0;

async Task Measure()
{
    for (int round = -16; round < elapsed.Length; round++)
    {
        using var cancellation = new CancellationTokenSource();
        for (int i = 0; i < depth; i++) tasks[i] = slots[i].Read(pipe, data[i], cancellation.Token);
        // Ordered after every IN submission. No CAN configuration or frame traffic.
        var barrier = device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 8,
                0, 0, configuration, guard.Token);
#if FIXED_STUDY
        int length = consumer.Fixed ? consumer.Result(barrier) : await barrier;
#else
        int length = await barrier;
#endif
        if (length != 1 || configuration[0] != 1)
            throw new IOException("GET_CONFIGURATION failed");
#if FIXED_STUDY
        if (consumer.Fixed) consumer.Delay(10);
        else
#endif
            await Task.Delay(10, guard.Token);
        if (tasks.Any(t => t.IsCompleted)) throw new IOException("IN was not silent");
        long start = Stopwatch.GetTimestamp();
        cancellation.Cancel();
#if FIXED_STUDY
        if (consumer.Fixed) consumer.Drain(tasks);
        else
#endif
            await ((Task)Task.WhenAll(tasks.Select(op => op.Task))).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        long ns = Stopwatch.GetTimestamp() - start;
        foreach (var task in tasks)
        {
            if (!task.IsCompleted) throw new IOException("Expected canceled task");
            try { task.Take(); throw new IOException("Expected cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancellation.Token) { }
        }
        long throughTake = Stopwatch.GetTimestamp() - start;
        if (round >= 0)
        {
            elapsed[round] = ns;
            consumed[round] = throughTake;
        }
    }
}
