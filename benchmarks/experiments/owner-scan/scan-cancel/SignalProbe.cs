using System.Threading.Channels;

using var stop = new CancellationTokenSource();
foreach (bool cancellable in new[] { true, false, false, true })
{
    var channel = Channel.CreateBounded<byte>(new BoundedChannelOptions(1) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    var token = cancellable ? stop.Token : CancellationToken.None;
    Run(channel, token, 4096);
    long before = GC.GetAllocatedBytesForCurrentThread();
    Run(channel, token, 65536);
    long after = GC.GetAllocatedBytesForCurrentThread();
    Console.WriteLine($"{Environment.Version} cancellable={cancellable} bytes per pending read={(after-before)/65536.0:F3}");
}
static void Run(Channel<byte> channel, CancellationToken token, int count)
{
    for (int i = 0; i < count; ++i)
    {
        var read = channel.Reader.ReadAsync(token);
        if (read.IsCompleted || !channel.Writer.TryWrite(1) || read.GetAwaiter().GetResult() != 1) throw new InvalidOperationException();
    }
}
