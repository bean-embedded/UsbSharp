using UsbSharp;
using UsbSharp.Descriptors;
using UsbSharp.Linux;

internal static class BoardUrbCases
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(8);

    internal static async Task Receipts(ushort product, bool inline = false)
    {
        AppContext.SetSwitch("UsbSharp.Linux.ExperimentalDirectSubmit", true);
        var match = UsbSharp.Discovery.UsbDiscovery.Find(0x34b7, product).Single();
        await using var device = match.Open();
        var endpoints = device.ClaimInterface(1).QueryActiveEndpoints();
        var input = endpoints.Single(e => e.PipeId == 0x82);
        var output = endpoints.Single(e => e.PipeId == 0x02);
        if (inline) device.RunInline(queue => Exercise(null, queue));
        else Exercise(device.EnableCompletionSignal(), null);
        Check(!inline || device.IsDisposed, "inline device remained open");
        Console.WriteLine($"PASS receipt third-read cancellation, stale copy and slice guards: 32 rounds, 96 replies, inline={inline}");

        void Exercise(UsbfsCompletionSignal? signal, UsbfsUrbQueue? queue)
        {
            void Wait()
            {
                if (queue is null) Check(signal!.Wait(8000), "receipt wake");
                else queue.Pump(1000);
            }
            var slots = Enumerable.Range(0, 4).Select(_ => new UsbfsResultSlot()).ToArray();
            var buffers = slots.Select(_ => new byte[514]).ToArray();
            var reads = new UsbfsReceipt[4];
            var write = new UsbfsResultSlot();
            var query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
            using var limit = new CancellationTokenSource(Guard);
            int Read(UsbfsReceipt receipt)
            {
                while (!receipt.IsCompleted) Wait();
                return receipt.GetResult();
            }
            for (int round = 0; round < 32; round++)
            {
                using var third = new CancellationTokenSource();
                var stale = reads[2];
                for (int i = 0; i < 4; i++)
                {
                    Array.Fill(buffers[i], (byte)0xcc);
                    reads[i] = device.ReadReceipt(slots[i], input, buffers[i].AsMemory(1,512),
                        i == 2 ? third.Token : limit.Token);
                }
                if (round != 0)
                {
                    bool rejected = false;
                    try { stale.GetResult(); }
                    catch (InvalidOperationException) { rejected = true; }
                    Check(rejected, "stale copy still usable");
                }
                var barrier = device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device,
                    8, 0, 0, new byte[1], limit.Token);
                while (!barrier.IsCompleted) Wait();
                Check(barrier.GetAwaiter().GetResult() == 1 && reads.All(x => !x.IsCompleted), "four pending IN");
                if (inline) third.CancelAfter(5); // canceled by a timer while the owner waits in poll
                else third.Cancel();
                try { Read(reads[2]); throw new Exception("missing independent cancellation"); }
                catch (OperationCanceledException error) when (error.CancellationToken == third.Token) { }
                foreach (int i in new[] { 0, 1, 3 })
                {
                    Check(!reads[i].IsCompleted, "unrelated input affected");
                    Check(Read(device.WriteReceipt(write, output, query, limit.Token)) == query.Length, "short OUT");
                    int n = Read(reads[i]);
                    var data = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, buffers[i].AsSpan(1,n));
                    Usb2CanFdProtocol.DescribeVersion(data, product);
                    Check(buffers[i][0] == 0xcc && !buffers[i].AsSpan(1+n).ContainsAnyExcept((byte)0xcc), "slice");
                }
            }
        }
    }

    internal static void VerifyVersions()
    {
        // Fixed S and D GET_VERSION vectors. Reject a valid CRC for the wrong model.
        var single = Convert.FromHexString("A506000600415553020000D3AC5A");
        var dual = Convert.FromHexString("A506002200415544020001303237366264622044656320203320323032362031373A30393A343137165A");
        string Describe(byte[] frame, ushort pid) =>
            Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, frame), pid);

        Check(Describe(single, 0x6877) == "AUS 2.0.0", "S version payload");
        Check(Describe(dual, 0x6632).StartsWith("AUD 2.0.1 (", StringComparison.Ordinal), "D version payload");
        foreach (var (frame, pid) in new[] { (single, (ushort)0x6632), (dual, (ushort)0x6877) })
        {
            try { Describe(frame, pid); throw new InvalidOperationException("wrong model accepted"); }
            catch (InvalidDataException) { }
        }
        Console.WriteLine("PASS GET_VERSION identity: 6877/AUS, 6632/AUD, rejected swapped PIDs");
    }

    internal static async Task Run(string mode, ushort product)
    {
        var snapshot = UsbfsDeviceInfo.Find(0x34b7, product).Single();
        Console.WriteLine($"Board 34b7:{product:x4} on {snapshot.Node}");
        await using var session = UsbfsSession.Open(snapshot);
        session.Claim(1);
        // Single-setting firmware: don't issue a redundant SET_INTERFACE before these tests.
        // It can reset the data toggle even when the alternate setting number is unchanged.
        var endpoints = session.LoadEndpoints(1);
        var input = endpoints.Single(x => x.Address == 0x82 && (x.Attributes & 3) == 2);
        var output = endpoints.Single(x => x.Address == 0x02 && (x.Attributes & 3) == 2);
        // Test a genuine endpoint-zero short control read through SUBMITURB.
        byte[] raw = new byte[64];
        int size = await session.ControlAsync(0x80, 6, 0x0100, 0, raw, 2000).WaitAsync(Guard);
        Check(size == 18 && UsbDeviceDescriptor.Parse(raw.AsSpan(0, size)) == session.Descriptor, "control descriptor");
        Console.WriteLine("PASS async Control IN: requested 64 B, matched 18 B device descriptor");

        if (mode == "board-l2-disconnect")
        {
            // Give a human operator time to unplug. The other three reads must then drain promptly.
            var pending = Enumerable.Range(0, 4).Select(_ => session.TransferAsync(1, input, new byte[512], 90000)).ToArray();
            // A control completion following the four submissions proves they were accepted first.
            Check(await session.ControlAsync(0x80, 8, 0, 0, new byte[1], 2000).WaitAsync(Guard) == 1, "submission barrier");
            Check(pending.All(x => !x.IsCompleted), "pending before detach");
            Console.WriteLine("READY 4 pending URBs; disconnect device now");
            await Task.WhenAny(pending).WaitAsync(TimeSpan.FromSeconds(85));
            foreach (var task in pending)
            {
                try { await task.WaitAsync(Guard); throw new InvalidOperationException("Pending URB succeeded after detach"); }
                catch (UsbException ex) when (ex.Error == UsbError.DeviceDisconnected || ex.NativeErrorCode is 71 or 104 or 2) { Console.WriteLine($"disconnect completion errno={ex.NativeErrorCode}"); }
            }
            await session.DisposeAsync().AsTask().WaitAsync(Guard);
            Console.WriteLine("PASS detach with four in-flight reads and bounded close");
            return;
        }

        byte[] query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
        var preflight = new byte[512];
        var preRead = session.TransferAsync(1, input, preflight, 2000);
        Check(await session.TransferAsync(1, output, query, 2000).WaitAsync(Guard) == query.Length, "preflight OUT length");
        int preSize = await preRead.WaitAsync(Guard);
        string version = Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, preflight.AsSpan(0, preSize)), product);
        Console.WriteLine($"PASS depth-one Bulk IN/OUT: {preSize} B {version}");
        if (mode == "board-l2-cancel" || mode == "board-l2-depth4")
        {
            await DepthFour(session, input, output, query, mode == "board-l2-cancel", preflight.AsMemory(0, preSize));
            return;
        }
        // A quiet board lets a deadline or Dispose supply the only wake.
        var deadline = session.TransferAsync(1, input, new byte[512], 100);
        try { await deadline.WaitAsync(Guard); throw new InvalidOperationException("expected deadline"); }
        catch (TimeoutException) when (deadline.IsFaulted) { }
        Console.WriteLine("PASS silent Bulk IN reports the request's deadline after reap");

        var closing = Enumerable.Range(0, 4).Select(_ => session.TransferAsync(1, input, new byte[512])).ToArray();
        Check(await session.ControlAsync(0x80, 8, 0, 0, new byte[1], 2000).WaitAsync(Guard) == 1, "close submission barrier");
        await session.DisposeAsync().AsTask().WaitAsync(Guard);
        foreach (var task in closing)
        {
            try { await task; throw new InvalidOperationException("silent read survived close"); }
            catch (ObjectDisposedException) { }
        }
        await using var reopened = UsbfsSession.Open(snapshot);
        reopened.Claim(1); reopened.Release(1);
        Console.WriteLine("PASS silent close drained all four URBs and allowed reopen and claim");
    }

    private static async Task DepthFour(UsbfsSession session, UsbEndpointDescriptor input, UsbEndpointDescriptor output, byte[] query, bool cancelThird, ReadOnlyMemory<byte> expected)
    {
        for (int round = 0; round < 32; round++)
        {
            using var cancel = new CancellationTokenSource();
            var buffers = Enumerable.Range(0, 4).Select(_ => new byte[512]).ToArray();
            var reads = buffers.Select((b, i) => session.TransferAsync(1, input, b, 5000, cancelThird && i == 2 ? cancel.Token : default)).ToArray();
            Check(await session.ControlAsync(0x80, 8, 0, 0, new byte[1], 2000).WaitAsync(Guard) == 1, "submission barrier");
            Check(reads.All(x => !x.IsCompleted), "4 pending before cancellation");
            if (cancelThird)
            {
                cancel.Cancel();
                try { await reads[2].WaitAsync(Guard); throw new InvalidOperationException("third read did not cancel"); }
                catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            }
            for (int slot = 0; slot < 4; slot++)
            {
                if (cancelThird && slot == 2) continue;
                Check(!reads[slot].IsCompleted, "unrelated read completed early");
                Check(await session.TransferAsync(1, output, query, 2000).WaitAsync(Guard) == query.Length, "Bulk OUT length");
                int n;
                try { n = await reads[slot].WaitAsync(Guard); }
                catch (Exception ex) { throw new IOException($"round={round + 1} slot={slot} read tasks: {string.Join(',', reads.Select(x => x.Status))}", ex); }
                Check(n < buffers[slot].Length, "short Bulk IN");
                Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, buffers[slot].AsSpan(0, n));
                Check(buffers[slot].AsSpan(0, n).SequenceEqual(expected.Span), "version reply differs from preflight");
            }
        }
        Console.WriteLine(cancelThird ? "PASS 32 rounds: third Bulk IN canceled with original token; 96 verified short replies on the other slots"
            : "PASS 32 rounds of depth-four Bulk: 128 verified short replies");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
