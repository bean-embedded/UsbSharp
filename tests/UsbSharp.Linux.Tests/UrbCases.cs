using System.Collections.Concurrent;
using UsbSharp.Linux;

internal static class UrbCases
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    internal static async Task Run()
    {
        var port = new Port();
        var queue = new UsbfsUrbQueue(port);
        try
        {
            using var token = new CancellationTokenSource();
            var first = queue.Submit(3, 0x81, new byte[32], 32, -1, default);
            var canceled = queue.Submit(3, 0x81, new byte[32], 32, -1, token.Token);
            nint a = port.Submissions.Take(Guard), b = port.Submissions.Take(Guard);
            token.Cancel();
            Check(port.Discards.Take(Guard) == b && !canceled.IsCompleted && !first.IsCompleted, "discard is not completion");
            port.Complete(b, -104, 0);
            try { await canceled.WaitAsync(Guard); throw new Exception("expected cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == token.Token) { }
            port.Complete(a, 0, 3);
            Check(await first.WaitAsync(Guard) == 3, "short IN count");

            using var late = new CancellationTokenSource();
            port.RaceDiscard = true;
            var wins = queue.Submit(3, 0x81, new byte[32], 32, -1, late.Token);
            nint win = port.Submissions.Take(Guard);
            late.Cancel();
            Check(port.Discards.Take(Guard) == win && !wins.IsCompleted, "EINVAL must not retire the request");
            port.RaceDiscard = false;
            port.Complete(win, 0, 7);
            Check(await wins.WaitAsync(Guard) == 7, "native completion wins cancellation race");

            port.FailSubmit = true;
            var rejected = queue.Submit(3, 1, new byte[1], 1, -1, default);
            await ExpectUsb(rejected, 12);
            port.FailSubmit = false;
            Check(port.Submissions.Count == 0, "failed submit had no accepted URB");

            var timeout = queue.Submit(3, 0x81, new byte[8], 8, 300, default);
            nint t = port.Submissions.Take(Guard);
            Check(port.Discards.Take(Guard) == t && !timeout.IsCompleted, "deadline needs reap");
            port.Complete(t, -2, 0);
            try { await timeout.WaitAsync(Guard); throw new Exception("expected timeout"); }
            catch (TimeoutException) when (timeout.IsFaulted) { }

            using var partialCancel = new CancellationTokenSource();
            var buffer = new byte[8];
            var partialCanceled = queue.Submit(2, 0, new byte[16], 8, -1, partialCancel.Token, buffer);
            nint pc = port.Submissions.Take(Guard);
            partialCancel.Cancel();
            Check(port.Discards.Take(Guard) == pc, "partial cancel target");
            port.SetControlByte(pc, 33);
            port.Complete(pc, -104, 1);
            try { await partialCanceled.WaitAsync(Guard); throw new Exception("expected partial cancel"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == partialCancel.Token)
            { Check(buffer[0] == 33 && ex.Data["BytesTransferred"] is 1, "partial cancel length and payload"); }

            var dest = new byte[8];
            var partial = queue.Submit(2, 0, new byte[16], 8, -1, default, dest);
            nint c = port.Submissions.Take(Guard);
            port.SetControlByte(c, 41);
            port.Complete(c, -32, 1);
            Check((await ExpectUsb(partial, 32)).BytesTransferred == 1 && dest[0] == 41, "partial control read and status");

            var zero = queue.Submit(3, 1, [], 0, -1, default);
            port.Complete(port.Submissions.Take(Guard), 0, 0);
            Check(await zero.WaitAsync(Guard) == 0, "real zero length request");
            var excessive = queue.Submit(3, 0x81, new byte[2], 2, -1, default);
            port.Complete(port.Submissions.Take(Guard), 0, 3);
            try { await excessive.WaitAsync(Guard); throw new Exception("expected length bounds check"); }
            catch (InvalidDataException) { }

            var silent = queue.Submit(3, 0x81, new byte[2], 2, -1, default);
            nint d = port.Submissions.Take(Guard);
            var stopped = queue.Stop();
            Check(port.Discards.Take(Guard) == d && !stopped.IsCompleted && !silent.IsCompleted, "close before terminal");
            port.Complete(d, -2, 0);
            try { await silent.WaitAsync(Guard); throw new Exception("expected close"); }
            catch (ObjectDisposedException) { }
            await stopped.WaitAsync(Guard);
            Check(port.CloseCount == 1, "close once");
        }
        finally { await queue.Stop().WaitAsync(Guard); }

        await FourReadDisconnect();
        port = new Port();
        queue = new UsbfsUrbQueue(port);
        try
        {
            var lost = queue.Submit(3, 0x81, new byte[2], 2, -1, default);
            nint address = port.Submissions.Take(Guard);
            port.ReadBeforeClose = address;
            port.Disconnect(); // no terminal pointer can be reaped; last close must precede release
            await ExpectUsb(lost, 19);
            await queue.Stop().WaitAsync(Guard);
            Check(port.CloseCount == 1 && port.ReadBeforeClose == 0, "fallback close was invoked with the URB still alive");
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        port = new Port { RaceDiscard = true };
        queue = new UsbfsUrbQueue(port);
        try
        {
            var lost = queue.Submit(3, 0x81, new byte[2], 2, -1, default);
            port.ReadBeforeClose = port.Submissions.Take(Guard);
            await queue.Stop().WaitAsync(Guard); // kernel never made an address reapable
            Check(port.CloseCount == 1 && port.ReadBeforeClose == 0, "shutdown grace closes before freeing native structure");
            try { await lost.WaitAsync(Guard); throw new Exception("expected close after grace"); }
            catch (ObjectDisposedException) { }
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS URB injected: discard/reap, success racing cancel, submit error, deadline, short/partial/zero completions, close and disconnect");
    }

    // Keep only weak references to the arrays in the test. An unreleased pin is a GC root.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (Task<int> Task, WeakReference Buffer) SubmitTracked(UsbfsUrbQueue queue, CancellationToken token)
    {
        var data = new byte[512];
        return (queue.Submit(3, 0x82, data, data.Length, -1, token), new WeakReference(data));
    }

    private static async Task FourReadDisconnect()
    {
        // Replay the four different slots observed on the directly connected D board.
        using var oldToken = new CancellationTokenSource();
        var port = new Port();
        var queue = new UsbfsUrbQueue(port);
        var reads = Enumerable.Range(0, 4).Select(_ => SubmitTracked(queue, oldToken.Token)).ToArray();
        try
        {
            var addresses = reads.Select(_ => port.Submissions.Take(Guard)).ToArray();
            Check(addresses.Distinct().Count() == 4, "in-flight URB identity");
            int[] errors = [71, 108, 108, 108];
            // Completion order is independent of submission order.
            foreach (int i in new[] { 2, 0, 3, 1 }) port.Complete(addresses[i], -errors[i], 0);
            port.Disconnect();
            for (int i = 0; i < reads.Length; i++)
                Check((await ExpectUsb(reads[i].Task, errors[i])).BytesTransferred == 0, "disconnect byte count");
            await queue.Stop().WaitAsync(Guard);
            GC.Collect();
            Check(reads.All(read => !read.Buffer.IsAlive), "disconnected buffers still rooted");
            Check(port.CloseCount == 1, "disconnect closed device more than once");
        }
        finally { await queue.Stop().WaitAsync(Guard); }

        var nextPort = new Port();
        var next = new UsbfsUrbQueue(nextPort);
        try
        {
            var read = next.Submit(3, 0x82, new byte[512], 512, -1, default);
            var address = nextPort.Submissions.Take(Guard);
            oldToken.Cancel();
            nextPort.Complete(address, 0, 42);
            Check(await read.WaitAsync(Guard) == 42 && nextPort.Discards.Count == 0, "old token canceled a new read");
        }
        finally { await next.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS injected four-read disconnect: status mapping, array collection, old-token isolation");
    }

    private static async Task<UsbfsException> ExpectUsb(Task task, int errno)
    {
        try { await task.WaitAsync(Guard); }
        catch (UsbfsException ex) when (ex.Errno == errno) { return ex; }
        throw new Exception($"expected errno {errno}");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Port : IUsbfsUrbPort
    {
        internal readonly TimedQueue Submissions = new(), Discards = new();
        private readonly ConcurrentQueue<nint> ready = new();
        private readonly AutoResetEvent signal = new(false);
        internal volatile bool FailSubmit, RaceDiscard;
        private volatile bool disconnected;
        internal nint ReadBeforeClose;
        internal int CloseCount;
        public void Submit(nint address)
        {
            if (FailSubmit) throw new UsbfsException("fake submit", 12);
            Submissions.Add(address);
        }
        public void Discard(nint address)
        {
            bool race = RaceDiscard;
            Discards.Add(address);
            if (race) throw new UsbfsException("fake discard", 22);
        }
        public nint Reap() => ready.TryDequeue(out nint address) ? address : 0;
        public bool Wait(int milliseconds) { signal.WaitOne(milliseconds); return disconnected; }
        public void Wake() => signal.Set();
        internal void Disconnect() { disconnected = true; Wake(); }
        internal unsafe void Complete(nint address, int status, int count)
        {
            var urb = (UsbfsUrb*)address;
            urb->Status = status; urb->ActualLength = count;
            ready.Enqueue(address); Wake();
        }
        internal unsafe void SetControlByte(nint address, byte value) => ((byte*)((UsbfsUrb*)address)->Buffer)[8] = value;
        public unsafe void CloseDevice()
        {
            CloseCount++;
            if (ReadBeforeClose != 0)
            {
                Check(((UsbfsUrb*)ReadBeforeClose)->Endpoint == 0x81, "close boundary before freeing native structure");
                ReadBeforeClose = 0;
            }
        }
        public void Dispose() => signal.Dispose();
    }

    private sealed class TimedQueue
    {
        private readonly BlockingCollection<nint> values = new();
        internal void Add(nint value) => values.Add(value);
        internal int Count => values.Count;
        internal nint Take(TimeSpan timeout) => values.TryTake(out var value, timeout) ? value : throw new TimeoutException("expected URB operation");
    }
}
