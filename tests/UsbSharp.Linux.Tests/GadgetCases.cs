using UsbSharp;
using UsbSharp.Descriptors;
using UsbSharp.Linux;

internal static class GadgetCases
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    internal static async Task Run()
    {
        var uid = File.ReadLines("/proc/self/status").Single(x => x.StartsWith("Uid:", StringComparison.Ordinal));
        Check(uid.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[2] == "1000", "probe effective uid");
        Console.WriteLine("GUEST probe effective uid=1000");
        var snapshot = UsbfsDeviceInfo.Find(0xf055, 0x1102).Single();
        var path = Directory.ResolveLinkTarget($"/sys/bus/usb/devices/{snapshot.Topology}", true)?.FullName;
        if (path?.Contains("/dummy_hcd.0/", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("The selected device must belong to dummy_hcd.0.");
        var initialFds = UsbDescriptors(snapshot.Node);
        foreach (byte target in new byte[] { 7, 0 })
        {
            await RunSetting(snapshot, target);
            Check(UsbDescriptors(snapshot.Node) == initialFds, "device or eventfd still open after closing session");
        }
        await FixedCustomRead(snapshot);
        await RuntimeSwitches(snapshot);
        await ReceiptSwitch(snapshot);
        InlineSwitch(snapshot);
        Check(UsbDescriptors(snapshot.Node) == initialFds, "runtime switches left descriptors open");
        Console.WriteLine("PASS USB and eventfd counts returned to baseline");
        Console.WriteLine("PASS gadget-l2");
    }

    private static void InlineSwitch(UsbfsDeviceInfo snapshot)
    {
        using var session = UsbfsSession.Open(snapshot);
        session.Claim(0);
        session.Claim(1);
        var old = session.LoadEndpoints(0, out var setting).Single(e => (e.Address & 0x80) != 0);
        var observer = session.LoadEndpoints(1).Single();
        byte target = setting == 0 ? (byte)7 : (byte)0;
        session.RunInline(q =>
        {
            void Until(Func<bool> condition)
            {
                long end = Environment.TickCount64 + 5000;
                while (!condition())
                {
                    Check(Environment.TickCount64 < end, "inline gadget deadline");
                    q.Pump(50);
                }
            }
            Throws<InvalidOperationException>(session.Dispose);
            Throws<InvalidOperationException>(() => session.DisposeAsync());
            Throws<InvalidOperationException>(() => session.SetAlternateAsync(0, target));
            var slot = new UsbfsResultSlot();
            var held = session.TransferReceipt(slot, 0, old, new byte[old.MaxPacketSize], default);
            var result = new byte[8];
            var independent = session.TransferReceipt(new(), 1, observer, result, default);
            var change = Task.Run(() => session.SetAlternateAsync(0, target));
            Until(() => change.IsCompleted);
            change.GetAwaiter().GetResult();
            Check(held.IsCompleted && !independent.IsCompleted, "wrong interface drained");
            try { held.GetResult(); throw new Exception("missing interface change"); }
            catch (UsbException error) when (error.Error == UsbError.InterfaceChanged) { }
            Throws<ArgumentException>(() => session.TransferReceipt(slot, 0, old, result, default));
            var release = session.ControlAsync(0x40, 0x5c, 42, target, [], 2000);
            Until(() => release.IsCompleted && independent.IsCompleted);
            Check(release.GetAwaiter().GetResult() == 0 && independent.GetResult() == 2 &&
                result[0] == target && result[1] == 42, "independent receipt after change");
            var current = session.LoadEndpoints(0).Single(e => (e.Address & 0x80) != 0);
            var last = session.TransferReceipt(slot, 0, current, new byte[current.MaxPacketSize], default);
            var close = Task.Run(async () => await session.DisposeAsync());
            Until(() => last.IsCompleted);
            Throws<ObjectDisposedException>(() => last.GetResult());
            close.WaitAsync(Guard).GetAwaiter().GetResult();
        });
        Check(session.IsDisposed, "inline scope leaked fd");
        Console.WriteLine("PASS inline gadget: reentrant disposal rejected, external switch, independent endpoint, close");
    }

    private static async Task ReceiptSwitch(UsbfsDeviceInfo snapshot)
    {
        AppContext.SetSwitch("UsbSharp.Linux.ExperimentalDirectSubmit", true);
        await using var session = UsbfsSession.Open(snapshot);
        session.Claim(0);
        var old = session.LoadEndpoints(0, out byte setting).Single(e => (e.Address & 0x80) != 0);
        var signal = session.EnableCompletionSignal();
        var slot = new UsbfsResultSlot();
        var request = session.TransferReceipt(slot, 0, old, new byte[old.MaxPacketSize], default);
        byte[] actual = new byte[1];
        Check(await session.ControlAsync(0x81, 10, 0, 0, actual, 2000).WaitAsync(Guard) == 1 &&
            actual[0] == setting && !request.IsCompleted, "in-flight receipt");
        byte target = setting == 0 ? (byte)7 : (byte)0;
        await session.SetAlternateAsync(0, target).WaitAsync(Guard);
        Check(request.IsCompleted, "setting change must retire the original URB");
        try { request.GetResult(); throw new Exception("receipt survived change"); }
        catch (UsbException error) when (error.Error == UsbError.InterfaceChanged) { }
        Throws<ArgumentException>(() => session.TransferReceipt(slot, 0, old, new byte[8], default));
        var current = session.LoadEndpoints(0);
        var input = current.Single(e => (e.Address & 0x80) != 0);
        var output = current.Single(e => (e.Address & 0x80) == 0);
        Check(await session.ControlAsync(0x40, 0x5a, 3, target, [0xa5], 2000).WaitAsync(Guard) == 1, "arm echo");
        var writeSlot = new UsbfsResultSlot();
        for (byte i = 0; i < 3; i++)
        {
            byte[] reply = new byte[input.MaxPacketSize], message = [target, 0x31, i];
            var next = session.TransferReceipt(slot, 0, input, reply, default);
            var write = session.TransferReceipt(writeSlot, 0, output, message, default);
            while (!next.IsCompleted || !write.IsCompleted) Check(signal.Wait(5000), "receipt echo wake");
            Check(write.GetResult() == message.Length && next.GetResult() == message.Length &&
                reply.AsSpan(0, message.Length).SequenceEqual(message), "receipt echo");
        }
        Console.WriteLine("PASS receipt interrupt switch, stale endpoint rejection and new setting echo");
    }

    private static async Task FixedCustomRead(UsbfsDeviceInfo snapshot)
    {
        await using var session = UsbfsSession.Open(snapshot);
        session.Claim(0);
        var input = session.LoadEndpoints(0).Single(x => (x.Address & 0x80) != 0);
        var signal = session.EnableCompletionSignal();
        using var stop = new CancellationTokenSource();
        using var unpin = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var memory = new ProbeBuffer(input.MaxPacketSize);
        memory.OnUnpin = () =>
        {
            unpin.Set();
            Check(release.Wait(Guard), "unpin release");
        };
        var waiting = session.TransferMemoryAsync(0, input, memory.Slice, -1, stop.Token);
        try
        {
            Check(await session.ControlAsync(0x81, 10, 0, 0, new byte[1], 2000).WaitAsync(Guard) == 1,
                "fixed submission barrier");
            Check(signal.Wait(5000) && !waiting.IsCompleted, "control wake");
            stop.Cancel();
            Check(unpin.Wait(Guard) && signal.Wait(5000) && !waiting.IsCompleted && !memory.Idle,
                "inner completion does not release caller memory");
        }
        finally { release.Set(); }
        Check(signal.Wait(5000) && waiting.IsCanceled, "outer task must signal after unpin");
        try { await waiting; throw new Exception("expected custom cancellation"); }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token) { }
        memory.Check(1);
        Console.WriteLine("PASS fixed consumer custom memory: notify again after Unpin");
    }

    private static (int Usb, int Events) UsbDescriptors(string node)
    {
        var links = Directory.EnumerateFiles("/proc/self/fd").Select(path => new FileInfo(path).LinkTarget).ToArray();
        return (links.Count(target => target == node), links.Count(target => target == "anon_inode:[eventfd]"));
    }

    private static async Task RunSetting(UsbfsDeviceInfo snapshot, byte target)
    {
        await using var session = UsbfsSession.Open(snapshot);
        session.Claim(0);
        var config = session.ActiveConfiguration() ?? throw new InvalidDataException("Not configured");
        var settings = config.Interfaces.Single(x => x.InterfaceNumber == 0).AlternateSettings;
        Check(settings.Select(x => x.AlternateSetting).SequenceEqual(new byte[] { 0, 7 }), "non-contiguous settings");
        var released = session.LoadEndpoints(0);
        session.Release(0);
        session.Claim(0);
        var original = session.LoadEndpoints(0);
        CheckPair(original, 0);
        RejectStale(session, released);
        Throws<ArgumentOutOfRangeException>(() => session.SetAlternate(0, 1));
        session.SetAlternate(0, 7);
        var second = session.LoadEndpoints(0);
        CheckPair(second, 7);
        RejectStale(session, original);
        if (target == 0)
        {
            session.SetAlternate(0, 0);
            RejectStale(session, second);
        }
        var current = session.LoadEndpoints(0);
        CheckPair(current, target);
        RejectStale(session, original); // even when the addresses match again
        // Looking up OUT separately must not invalidate the already selected IN endpoint.
        var nextLookup = session.LoadEndpoints(0);
        CheckPair(nextLookup, target);
        var input = current.Single(x => (x.Address & 0x80) != 0);
        var output = nextLookup.Single(x => (x.Address & 0x80) == 0);
        Console.WriteLine($"PASS alt={target} descriptor, invalid setting and stale snapshot checks");

        // Interrupt IN remains silent until the echo is started. Confirm it was submitted first.
        using var stop = new CancellationTokenSource();
        var waiting = session.TransferAsync(0, input, new byte[input.MaxPacketSize], 3000, stop.Token);
        byte[] actual = new byte[1];
        Check(await session.ControlAsync(0x81, 10, 0, 0, actual, 2000).WaitAsync(Guard) == 1 &&
            actual[0] == target && !waiting.IsCompleted, "GET_INTERFACE and pending interrupt");
        var fds = UsbDescriptors(snapshot.Node);
        Check(fds.Usb == 1 && fds.Events > 0, "expected an active USB fd and eventfd");
        Throws<InvalidOperationException>(() => session.SetAlternate(0, target == 0 ? (byte)7 : (byte)0));
        stop.Cancel();
        try { await waiting.WaitAsync(Guard); throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException e) when (e.CancellationToken == stop.Token) { }
        var timed = session.TransferAsync(0, input, new byte[input.MaxPacketSize], 80);
        try { await timed.WaitAsync(Guard); throw new Exception("Expected deadline"); }
        catch (TimeoutException) when (timed.IsFaulted) { }
        Console.WriteLine($"PASS alt={target} interrupt cancellation, deadline and setup guard");

        // An unsupported setup request must fail only that URB, leaving the next control usable.
        try
        {
            await session.ControlAsync(0xc0, 0x5b, 0, 0, new byte[1], 2000).WaitAsync(Guard);
            throw new InvalidOperationException("Unexpected response to unsupported setup");
        }
        catch (UsbException ex) when (ex.NativeErrorCode == 32) { }
        await CancelThird(session, input, output, target);
        Check(await session.ControlAsync(0x40, 0x5a, 65, target, [0xa5], 2000).WaitAsync(Guard) == 1, "control OUT");
        for (int i = 0; i <= 64; i++)
        {
            byte[] sent = new byte[i == 0 ? 0 : 1 + (i - 1) % output.MaxPacketSize];
            for (int j = 0; j < sent.Length; j++) sent[j] = (byte)(i + j + target);
            byte[] received = new byte[input.MaxPacketSize];
            Array.Fill(received, (byte)0xcc);
            var read = session.TransferAsync(0, input, received, 2000);
            Check(await session.TransferAsync(0, output, sent, 2000).WaitAsync(Guard) == sent.Length, "short interrupt write");
            int length = await read.WaitAsync(Guard);
            Check(length == sent.Length && received.AsSpan(0, length).SequenceEqual(sent), "echo payload");
            Check(!received.AsSpan(length).ContainsAnyExcept((byte)0xcc), "overwritten tail");
        }
        Console.WriteLine($"PASS alt={target} 65 interrupt OUT/IN echoes including zero, short and full packets after EP0 stall");
        var silent = session.TransferAsync(0, input, new byte[input.MaxPacketSize]);
        Check(await session.ControlAsync(0x81, 10, 0, 0, actual, 2000).WaitAsync(Guard) == 1 &&
            !silent.IsCompleted, "close barrier");
        await session.DisposeAsync().AsTask().WaitAsync(Guard);
        try { await silent.WaitAsync(Guard); throw new Exception("Expected closed read"); }
        catch (ObjectDisposedException) { }
        Console.WriteLine($"PASS alt={target} silent interrupt drain");
    }

    private static async Task RuntimeSwitches(UsbfsDeviceInfo snapshot)
    {
        await using var session = UsbfsSession.Open(snapshot);
        session.Claim(0);
        session.Claim(1);
        var initial = session.LoadEndpoints(0);
        CheckPair(initial, 0);
        var observer = session.LoadEndpoints(1).Single();
        Check(observer.Address == 0x8f, "interface 1 interrupt IN");
        var current = initial;
        for (byte round = 0; round < 16; round++)
        {
            byte target = (byte)(round % 2 == 0 ? 7 : 0);
            byte[] result = new byte[8];
            var independent = session.TransferAsync(1, observer, result, 4000);
            var input = current.Single(x => (x.Address & 0x80) != 0);
            var reads = Enumerable.Range(0, 4).Select(_ =>
                session.TransferAsync(0, input, new byte[input.MaxPacketSize], 4000)).ToArray();
            var actual = new byte[1];
            Check(await session.ControlAsync(0x81, 10, 0, 0, actual, 2000).WaitAsync(Guard) == 1 &&
                actual[0] == (target == 0 ? 7 : 0) && !independent.IsCompleted && reads.All(r => !r.IsCompleted),
                "five pending reads before switch");
            Throws<ArgumentOutOfRangeException>(() => session.SetAlternateAsync(0, 1));
            await session.SetAlternateAsync(0, target).WaitAsync(Guard);
            Check(reads.All(x => x.IsFaulted) && !independent.IsCompleted, "only target interface drained");
            foreach (var read in reads)
            {
                try { await read; throw new Exception("Expected interrupted read"); }
                catch (UsbException ex) when (ex.Error == UsbError.InterfaceChanged && ex.NativeErrorCode is 2 or 104) { }
            }
            RejectStale(session, current);
            RejectStale(session, initial);
            current = session.LoadEndpoints(0);
            CheckPair(current, target);
            Check(await session.ControlAsync(0x40, 0x5c, round, target, [], 2000).WaitAsync(Guard) == 0,
                "observer release");
            Check(await independent.WaitAsync(Guard) == 2 && result[0] == target && result[1] == round,
                "independent read survived setting change");
            Check(await session.ControlAsync(0x40, 0x5a, 3, target, [0xa5], 2000).WaitAsync(Guard) == 1,
                "echo after runtime switch");
            var newIn = current.Single(x => (x.Address & 0x80) != 0);
            var newOut = current.Single(x => (x.Address & 0x80) == 0);
            for (byte i = 0; i < 3; i++)
            {
                byte[] message = [target, round, i];
                var next = session.TransferAsync(0, newIn, result, 2000);
                Check(await session.TransferAsync(0, newOut, message, 2000).WaitAsync(Guard) == message.Length &&
                    await next.WaitAsync(Guard) == message.Length && result.AsSpan(0, message.Length).SequenceEqual(message),
                    "new endpoint transfer");
            }
        }
        Console.WriteLine("PASS runtime SET_INTERFACE: 16 switches, 64 reads drained, 16 unaffected reads, 48 new echoes");
        Check(await session.ControlAsync(0x40, 0x5d, 0, 0, [], 2000).WaitAsync(Guard) == 0, "arm SET_INTERFACE stall");
        try { await session.SetAlternateAsync(0, 7).WaitAsync(Guard); throw new Exception("Expected SET_INTERFACE failure"); }
        catch (UsbException ex) when (ex.NativeErrorCode == 32 && ex.Message.Contains("USBDEVFS_SETINTERFACE")) { }
        RejectStale(session, current);
        Throws<InvalidOperationException>(() => session.LoadEndpoints(0));
        await session.SetAlternateAsync(0, 7).WaitAsync(Guard);
        RejectStale(session, current);
        CheckPair(session.LoadEndpoints(0), 7);
        Console.WriteLine("PASS rejected native SET_INTERFACE invalidated old endpoints, retry confirmed setting 7");
    }

    private static async Task CancelThird(UsbfsSession session, UsbEndpointDescriptor input, UsbEndpointDescriptor output, byte target)
    {
        using var stop = new CancellationTokenSource();
        var buffers = Enumerable.Range(0, 4).Select(_ => new byte[input.MaxPacketSize]).ToArray();
        var reads = buffers.Select((b, i) => session.TransferAsync(0, input, b, 3000, i == 2 ? stop.Token : default)).ToArray();
        var actual = new byte[1];
        Check(await session.ControlAsync(0x81, 10, 0, 0, actual, 2000).WaitAsync(Guard) == 1 &&
              actual[0] == target && reads.All(r => !r.IsCompleted), "four pending interrupt reads");
        stop.Cancel();
        try { await reads[2].WaitAsync(Guard); throw new Exception("Expected third interrupt read to cancel"); }
        catch (OperationCanceledException e) when (e.CancellationToken == stop.Token) { }
        Check(await session.ControlAsync(0x40, 0x5a, 3, target, [0xa5], 2000).WaitAsync(Guard) == 1, "start three echoes");
        foreach (int slot in new[] { 0, 1, 3 })
        {
            byte[] payload = [target, (byte)slot];
            Check(!reads[slot].IsCompleted, "unrelated read already retired");
            Check(await session.TransferAsync(0, output, payload, 2000).WaitAsync(Guard) == 2, "interrupt OUT");
            Check(await reads[slot].WaitAsync(Guard) == 2 && buffers[slot].AsSpan(0, 2).SequenceEqual(payload),
                "unrelated interrupt read failed or received the wrong echo");
        }
        Console.WriteLine($"PASS alt={target} cancel third, ordered interrupt reads 1/2/4");
    }

    private static void RejectStale(UsbfsSession session, IReadOnlyList<UsbEndpointDescriptor> endpoints)
    {
        foreach (var endpoint in endpoints)
            Throws<ArgumentException>(() => session.TransferAsync(0, endpoint, new byte[32]));
    }

    private static void CheckPair(IReadOnlyList<UsbEndpointDescriptor> endpoints, byte setting)
    {
        byte expectedIn = setting == 0 ? (byte)0x85 : (byte)0x8a;
        byte expectedOut = setting == 0 ? (byte)0x03 : (byte)0x06;
        Check(endpoints.Count == 2 && endpoints.All(x => (x.Attributes & 3) == 3 &&
              x.MaxPacketSize == (setting == 0 ? 16 : 32) && x.Interval == 4) &&
              endpoints.Any(x => x.Address == expectedIn) && endpoints.Any(x => x.Address == expectedOut),
              "active interrupt pair");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); } catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
