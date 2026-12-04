using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using UsbSharp;
using UsbSharp.Discovery;

if (args is not [string directory, string build, string pairText] || !int.TryParse(pairText, out int pair)) return 2;
const int samples = 2048;
var info = UsbDeviceEnumerator.Enumerate(0x34b7, 0x6877).Single();
var command = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
using var assembly = File.OpenRead(typeof(UsbDevice).Assembly.Location);
var sha256 = Convert.ToHexString(SHA256.HashData(assembly));
for (int round = 1; round <= 2; round++)
{
    await using var device = info.Open();
    var pipes = device.GetAssociatedInterface(0).QueryEndpoints();
    var input = pipes.Single(x => x.PipeId == 0x82 && x.TransferType == UsbTransferType.Bulk);
    var output = pipes.Single(x => x.PipeId == 0x02 && x.TransferType == UsbTransferType.Bulk);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    var rows = Enumerable.Range(0, samples).Select(_ => new QueryTimes()).ToArray();
    string? version = null;
    var reader = device.OpenReadSession(input, 512, 1);
    try
    {
        foreach (var row in rows)
        {
            Volatile.Write(ref QueryTimes.Current, row);
            row.Claim = Stopwatch.GetTimestamp();
            var next = reader.ReadAsync(deadline.Token);
            row.WriteStart = Stopwatch.GetTimestamp();
            int written = await device.WriteAsync(output, command, deadline.Token);
            row.WriteEnd = Stopwatch.GetTimestamp();
            if (written != command.Length) throw new IOException("GET_VERSION 短写。");
            using (var block = await new ObservedRead(next, row))
            {
                row.Consumer = Stopwatch.GetTimestamp();
                var payload = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, block.Data.Span);
                if (payload.Length < 6 || !payload[..3].SequenceEqual("AUS"u8)) throw new InvalidDataException();
                version ??= Usb2CanFdProtocol.DescribeVersion(payload);
            }
            row.Returned = Stopwatch.GetTimestamp();
        }
    }
    finally { deadline.Cancel(); await reader.DisposeAsync(); }

    // 序列化发生在窗口外。时间戳相对于每次领取前，单位为 Stopwatch tick。
    using var log = File.CreateText(Path.Combine(directory, $"{pair}-{build}-{round}.jsonl"));
    log.WriteLine(JsonSerializer.Serialize(new { pair, build, round, samples, version, sha256,
        frequency = Stopwatch.Frequency, fields = new[] {"ready", "inline", "writeStart", "writeEnd", "awaitCheck", "register", "publishStart", "publishEnd", "resume", "lockStart", "lockAcquired", "consumer", "returned"} }));
    foreach (var r in rows)
    {
        if (r.Ready != (r.Register == 0) || r.WriteEnd < r.WriteStart || r.AwaitCheck < r.WriteEnd ||
            r.PublishStart < r.Claim || r.PublishEnd < r.PublishStart || r.Resume < r.PublishStart ||
            r.Resume < r.AwaitCheck || r.Consumer < r.Resume || r.Returned < r.Consumer ||
            (r.Register != 0 && (r.Register < r.AwaitCheck || r.Resume < r.Register)) ||
            ((build == "candidate" && !r.InlineBlock) != (r.LockStart != 0)) ||
            (r.LockStart != 0 && (r.LockStart < r.Resume || r.LockAcquired < r.LockStart || r.Consumer < r.LockAcquired)))
            throw new InvalidDataException("查询的时序或分类不一致。");
        long T(long value) => value == 0 ? -1 : value - r.Claim;
        log.WriteLine(JsonSerializer.Serialize(new long[] { r.Ready ? 1 : 0, r.InlineBlock ? 1 : 0,
            T(r.WriteStart), T(r.WriteEnd), T(r.AwaitCheck), T(r.Register), T(r.PublishStart), T(r.PublishEnd),
            T(r.Resume), T(r.LockStart), T(r.LockAcquired), T(r.Consumer), T(r.Returned) }));
    }
    await Task.Delay(100);
}
return 0;

// 记录编译器实际走的分支，并将续体直接传给原 ValueTaskAwaiter。
internal readonly struct ObservedRead(ValueTask<UsbReadBlock> result, QueryTimes row)
{
    public Awaiter GetAwaiter() => new(result.GetAwaiter(), row);
    public readonly struct Awaiter(ValueTaskAwaiter<UsbReadBlock> inner, QueryTimes row) : ICriticalNotifyCompletion
    {
        public bool IsCompleted
        {
            get
            {
                row.AwaitCheck = Stopwatch.GetTimestamp();
                return row.Ready = inner.IsCompleted;
            }
        }
        public void UnsafeOnCompleted(Action continuation)
        {
            row.Register = Stopwatch.GetTimestamp();
            inner.UnsafeOnCompleted(continuation);
        }
        public void OnCompleted(Action continuation)
        {
            row.Register = Stopwatch.GetTimestamp();
            inner.OnCompleted(continuation);
        }
        public UsbReadBlock GetResult()
        {
            row.Resume = Stopwatch.GetTimestamp();
            return inner.GetResult();
        }
    }
}
