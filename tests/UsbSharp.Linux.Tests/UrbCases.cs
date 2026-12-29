using UsbSharp;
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

            byte[] packet = [0xcc, 0xcc, 0xcc, 0xcc];
            var slice = queue.SubmitMemory(3, 0x82, packet.AsMemory(1, 2), 2, -1, default);
            nint ptr = port.Submissions.Take(Guard);
            port.SetPipeByte(ptr, 42);
            port.Complete(ptr, -71, 1);
            Check((await ExpectUsb(slice, 71)) is { Error: UsbError.TransferFailed, PipeId: 0x82, BytesTransferred: 1 } &&
                packet.AsSpan().SequenceEqual(new byte[] { 0xcc, 42, 0xcc, 0xcc }), "slice offset, guard and partial count");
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
        await AlternateCases();
        await QueueReuse();
        await BurstWake();
        await DirectCases();
        await CloseDuringDirectSubmit();
        await FixedSignalCases();
        await ReceiptCases();
        await ReceiptDisconnect();
        InlineCases();
        InlineBackpressure();
        port = new Port();
        queue = new UsbfsUrbQueue(port);
        try
        {
            var lost = queue.Submit(3, 0x81, new byte[2], 2, -1, default);
            nint address = port.Submissions.Take(Guard);
            port.ReadBeforeClose = address;
            port.Disconnect(); // no terminal pointer can be reaped; last close must precede release
            await ExpectDisconnect(lost);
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

    private static void InlineBackpressure()
    {
        // A stalled application cannot pump USB. An external close must not
        // reclaim the submitted buffers until the owner gets control back.
        var port = new Port();
        var queue = new UsbfsUrbQueue(port, inline: true);
        using var submitted = new ManualResetEventSlim();
        using var stopPosted = new ManualResetEventSlim();
        var close = Task.Run(async () =>
        {
            Check(submitted.Wait(Guard), "missing backpressure submissions");
            var stopped = queue.Stop();
            try
            {
                Check(!stopped.IsCompleted && port.CloseCount == 0 && port.Discards.Count == 0,
                    "external thread retired an owner's buffers");
            }
            finally { stopPosted.Set(); }
            await stopped.WaitAsync(Guard);
        });
        port.OnDiscard = id => port.Complete(id, -104, 0);
        queue.RunInline(q =>
        {
            var reads = Enumerable.Range(0, 4).Select(_ =>
                q.SubmitReceipt(new(), 3, 0x81, new byte[4], -1, default, 1)).ToArray();
            var first = port.Submissions.Take(Guard);
            port.Complete(first, 0, 2);
            submitted.Set();
            Check(stopPosted.Wait(Guard) && reads.All(r => !r.IsCompleted), "premature completion");
            q.Pump(1000);
            Check(reads[0].GetResult() == 2, "lost queued completion while closing");
            foreach (var pending in reads.Skip(1))
            {
                try { pending.GetResult(); throw new Exception("missing close error"); }
                catch (ObjectDisposedException) { }
            }
        });
        close.WaitAsync(Guard).GetAwaiter().GetResult();
        Check(port.CloseCount == 1 && port.Discards.Count == 3, "incorrect slow consumer drain");
        Console.WriteLine("PASS inline backpressure: external stop waits for owner, preserves completed read");
    }

    private static void InlineCases()
    {
        static void Throws<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T) { return; }
            throw new Exception($"Expected {typeof(T).Name}");
        }
        int owner = Environment.CurrentManagedThreadId;
        var port = new Port();
        var queue = new UsbfsUrbQueue(port, inline: true);
        int submits = 0, reaps = 0;
        port.BeforeSubmit = () => { Check(Environment.CurrentManagedThreadId == owner, "wrong submit thread"); submits++; };
        port.OnReap = () => { Check(Environment.CurrentManagedThreadId == owner, "wrong reap thread"); reaps++; };
        queue.RunInline(q =>
        {
            UsbfsReceipt Read(byte ep, CancellationToken token = default, int timeout = -1) =>
                q.SubmitReceipt(new(), 3, ep, new byte[8], timeout, token, 1);
            Throws<InvalidOperationException>(() => q.RunInline(_ => { }));
            Throws<InvalidOperationException>(() => q.ChangeInterface(1, () => { }));
            var busy = Enumerable.Range(0, 70).Select(_ => Read(0x81)).ToArray();
            var ids = busy.Select(_ => port.Submissions.Take(Guard)).ToArray();
            var status = Read(0x83);
            var statusId = port.Submissions.Take(Guard);
            using var cts = new CancellationTokenSource();
            var quiet = Read(0x82, cts.Token);
            nint cancelId = port.Submissions.Take(Guard);
            foreach (var id in ids) port.Complete(id, 0, 3);
            port.Complete(statusId, 0, 2);
            cts.Cancel();
            q.Pump(1000);
            Check(reaps == 64 && port.Discards.Take(Guard) == cancelId && !quiet.IsCompleted, "budget starved cancel");
            q.Pump(1000); // no further completion notification
            Check(status.GetResult() == 2 && busy.All(r => r.GetResult() == 3), "backlog starved status");
            port.Complete(cancelId, -104, 0);
            q.Pump(1000);
            Throws<OperationCanceledException>(() => quiet.GetResult());
            var timed = Read(0x81, timeout: 50);
            var timedId = port.Submissions.Take(Guard);
            q.Pump(1000);
            if (port.Discards.Count == 0) q.Pump(1000);
            Check(port.Discards.Take(Guard) == timedId && !timed.IsCompleted, "deadline must precede reap");
            port.Complete(timedId, -2, 0);
            q.Pump(1000);
            Throws<TimeoutException>(() => timed.GetResult());

            using var stop = new CancellationTokenSource();
            using var polling = new ManualResetEventSlim();
            var victim = Read(0x81, stop.Token);
            var address = port.Submissions.Take(Guard);
            port.BeforeWait = polling.Set;
            var remote = new Thread(() =>
            {
                if (!polling.Wait(Guard)) return;
                stop.Cancel();
            });
            remote.Start();
            q.Pump(2000);
            Check(remote.Join(Guard) && port.Discards.Take(Guard) == address, "external cancel did not wake poll");
            port.Complete(address, -104, 0);
            q.Pump(1000);
            Throws<OperationCanceledException>(() => victim.GetResult());
            var closing = Read(0x81);
            var closingId = port.Submissions.Take(Guard);
            polling.Reset();
            var close = Task.Run(async () =>
            {
                Check(polling.Wait(Guard), "owner outside poll");
                Throws<InvalidOperationException>(() => Read(0x81));
                Throws<InvalidOperationException>(() => q.Pump(0));
                var finished = q.Stop();
                Check(port.Discards.Take(Guard) == closingId && !closing.IsCompleted, "close before reap");
                port.Complete(closingId, -104, 0);
                await finished;
            });
            q.Pump(2000);
            close.WaitAsync(Guard).GetAwaiter().GetResult();
            Throws<ObjectDisposedException>(() => closing.GetResult());
        });
        Check(port.CloseCount == 1 && submits == reaps && reaps == 75, "inline thread and completion accounting");
        Throws<InvalidOperationException>(() => queue.Pump(0));

        var failedPort = new Port();
        var failed = new UsbfsUrbQueue(failedPort, inline: true);
        UsbfsReceipt interrupted = default;
        failedPort.OnDiscard = id => failedPort.Complete(id, -104, 0);
        Throws<ApplicationException>(() => failed.RunInline(q =>
        {
            interrupted = q.SubmitReceipt(new(), 3, 0x81, new byte[2], -1, default, 0);
            throw new ApplicationException("application stopped");
        }));
        Check(failedPort.CloseCount == 1, "consumer exception failed to close");
        Throws<ObjectDisposedException>(() => interrupted.GetResult());

        var lostPort = new Port();
        var lost = new UsbfsUrbQueue(lostPort, inline: true);
        lost.RunInline(q =>
        {
            var read = q.SubmitReceipt(new(), 3, 0x81, new byte[2], -1, default, 0);
            lostPort.ReadBeforeClose = lostPort.Submissions.Take(Guard);
            lostPort.Disconnect();
            q.Pump(1000);
            Check(lostPort.ReadBeforeClose == 0, "disconnect lifetime");
            try { read.GetResult(); throw new Exception("missing disconnect"); }
            catch (UsbException error) when (error.Error == UsbError.DeviceDisconnected) { }
        });
        Console.WriteLine("PASS inline: one owner, budget and status fairness, deadline, remote cancel/close, fault, disconnect");
    }

    private static async Task ReceiptCases()
    {
        var port = new Port();
        var signal = new UsbfsCompletionSignal();
        var queue = new UsbfsUrbQueue(port, direct: true, completionSignal: signal);
        var slot = new UsbfsResultSlot();
        UsbfsReceipt Submit(CancellationToken token = default, int timeoutMs = -1)
            => queue.SubmitReceipt(slot, 3, 0x81, new byte[8], timeoutMs, token, 1);
        static T Throws<T>(Action action) where T : Exception
        {
            try { action(); } catch (T error) { return error; }
            throw new Exception($"Expected {typeof(T).Name}");
        }
        void Wait(UsbfsReceipt receipt)
        {
            while (!receipt.IsCompleted) Check(signal.Wait(5000), "missing receipt wake");
        }

        try
        {
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            var skipped = Submit(canceled.Token);
            Check(skipped.IsCompleted && port.Submissions.Count == 0, "pre-cancel submitted");
            Check(Throws<OperationCanceledException>(() => skipped.GetResult()).CancellationToken == canceled.Token,
                "pre-canceled token");
            var empty = queue.SubmitReceipt(slot, 3, 0x81, default, -1, default, 1);
            Check(empty.GetResult() == 0 && port.Submissions.Count == 0, "empty read");
            port.FailWake = true;
            var noWake = Submit(timeoutMs: 100);
            port.FailWake = false;
            Throws<IOException>(() => noWake.GetResult());
            port.FailSubmit = true;
            var rejected = Submit();
            port.FailSubmit = false;
            Check(Throws<UsbException>(() => rejected.GetResult()).NativeErrorCode == 12, "failed submit");
            using var old = new CancellationTokenSource();
            var first = Submit(old.Token);
            var id = port.Submissions.Take(Guard);
            Throws<InvalidOperationException>(() => first.GetResult());
            Throws<InvalidOperationException>(() => Submit());
            port.Complete(id, 0, 5);
            Wait(first);
            Throws<InvalidOperationException>(() => Submit());
            var saved = first;
            Check(first.GetResult() == 5, "wrong receipt length");
            Throws<InvalidOperationException>(() => saved.GetResult());
            using var stop = new CancellationTokenSource();
            var second = Submit(stop.Token);
            Check(port.Submissions.Take(Guard) == id, "native storage not reused");
            old.Cancel();
            Throws<InvalidOperationException>(() => _ = saved.IsCompleted);
            Throws<InvalidOperationException>(() => saved.GetResult());
            stop.Cancel();
            Check(port.Discards.Take(Guard) == id && !second.IsCompleted, "discard granted early reuse");
            Throws<InvalidOperationException>(() => Submit());
            port.Complete(id, -104, 2);
            Wait(second);
            var cancel = Throws<OperationCanceledException>(() => second.GetResult());
            Check(cancel.CancellationToken == stop.Token && cancel.Data["BytesTransferred"] is 2, "cancel progress");

            using var zeroStop = new CancellationTokenSource();
            var zero = Submit(zeroStop.Token);
            id = port.Submissions.Take(Guard);
            zeroStop.Cancel();
            Check(port.Discards.Take(Guard) == id && !zero.IsCompleted, "zero-progress discard");
            port.Complete(id, -2, 0);
            Wait(zero);
            Check(Throws<OperationCanceledException>(() => zero.GetResult()).CancellationToken == zeroStop.Token,
                "zero-progress receipt lost its cancellation identity");
            Throws<InvalidOperationException>(() => zero.GetResult());
            using var lateStop = new CancellationTokenSource();
            var wins = Submit(lateStop.Token);
            id = port.Submissions.Take(Guard);
            lateStop.Cancel();
            Check(port.Discards.Take(Guard) == id, "missing racing discard");
            port.Complete(id, 0, 4);
            Wait(wins);
            Check(wins.GetResult() == 4, "successful completion must beat cancellation");

            byte[] guarded = [0xcc, 0xcc, 0xcc, 0xcc];
            var slice = queue.SubmitReceipt(slot, 3, 0x81, guarded.AsMemory(1, 2), -1, default, 1);
            id = port.Submissions.Take(Guard);
            port.SetPipeByte(id, 42);
            port.Complete(id, -71, 1);
            Wait(slice);
            var error = Throws<UsbException>(() => slice.GetResult());
            Check(error.BytesTransferred == 1 && error.NativeErrorCode == 71 && error.PipeId == 0x81 &&
                  guarded.AsSpan().SequenceEqual(new byte[] { 0xcc, 42, 0xcc, 0xcc }), "error and slice");
            var timed = Submit(timeoutMs: 250);
            id = port.Submissions.Take(Guard);
            Check(port.Discards.Take(Guard) == id && !timed.IsCompleted, "deadline before reap");
            port.Complete(id, -2, 0);
            Wait(timed);
            Throws<TimeoutException>(() => timed.GetResult());

            var changing = Submit();
            id = port.Submissions.Take(Guard);
            var switched = queue.ChangeInterface(1, () => Check(changing.IsCompleted, "switch before retirement"));
            Check(port.Discards.Take(Guard) == id, "change target");
            port.Complete(id, -104, 0);
            await switched.WaitAsync(Guard);
            Check(Throws<UsbException>(() => changing.GetResult()).Error == UsbError.InterfaceChanged, "change result");
            var held = Submit();
            port.Complete(port.Submissions.Take(Guard), 0, 7);
            Wait(held);
            // Close can drain another operation without waiting for an already
            // published result to be consumed. Neither receipt is a kernel handle.
            var other = queue.SubmitReceipt(new(), 3, 0x82, new byte[4], -1, default, 2);
            id = port.Submissions.Take(Guard);
            var close = queue.Stop();
            Check(port.Discards.Take(Guard) == id && !other.IsCompleted, "close before reap");
            port.Complete(id, -104, 0);
            await close.WaitAsync(Guard);
            Check(held.GetResult() == 7, "held result after close");
            Throws<ObjectDisposedException>(() => other.GetResult());
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS receipts: pending and held reuse, stale copies, progress, cancel, deadline, switch, close");
    }

    private static async Task ReceiptDisconnect()
    {
        var port = new Port();
        var signal = new UsbfsCompletionSignal();
        var queue = new UsbfsUrbQueue(port, direct: true, completionSignal: signal);
        try
        {
            var slot = new UsbfsResultSlot();
            var receipt = queue.SubmitReceipt(slot, 3, 0x81, new byte[32], -1, default, 1);
            port.ReadBeforeClose = port.Submissions.Take(Guard);
            port.Disconnect();
            Check(signal.Wait(5000) && receipt.IsCompleted && port.ReadBeforeClose == 0,
                "disconnect notified before final close");
            try { receipt.GetResult(); throw new Exception("missing disconnect"); }
            catch (UsbException e) when (e.Error == UsbError.DeviceDisconnected && e.PipeId == 0x81) { }
            Check(port.CloseCount == 1, "disconnect closed device twice");
        }
        finally { await queue.Stop().WaitAsync(Guard); }

        // Copied receipts can race to consume one result. Only one copy wins.
        var shared = new UsbfsResultSlot();
        for (int i = 0; i < 128; i++)
        {
            var issued = shared.Reserve();
            issued.Publish(i);
            int TryTake()
            {
                try { return issued.GetResult(); }
                catch (InvalidOperationException) { return -1; }
            }
            int[] values = await Task.WhenAll(Task.Run(TryTake), Task.Run(TryTake)).WaitAsync(Guard);
            Check(values.Min() == -1 && values.Max() == i, "duplicate or lost receipt result");
        }
        Console.WriteLine("PASS receipt disconnect and single consumption across copies");
    }

    private static async Task FixedSignalCases()
    {
        var port = new Port();
        var ready = new UsbfsCompletionSignal();
        var queue = new UsbfsUrbQueue(port, direct: true, completionSignal: ready);
        int wait = (int)Guard.TotalMilliseconds;
        try
        {
            // A single notification must survive the gap between task inspection and wait.
            var early = queue.Submit(3, 0x81, new byte[4], 4, -1, default);
            Check(!early.IsCompleted, "silent read completed");
            port.Complete(port.Submissions.Take(Guard), 0, 3);
            Check(await early.WaitAsync(Guard) == 3 && ready.Wait(wait) && !ready.Wait(0), "lost prior signal");
            var burst = Enumerable.Range(0, 8).Select(_ =>
                queue.Submit(3, 0x81, new byte[8], 8, -1, default)).ToArray();
            var ids = burst.Select(_ => port.Submissions.Take(Guard)).ToArray();
            for (int i = 7; i >= 0; i--) port.Complete(ids[i], 0, i);
            // A later setting barrier guarantees all eight Notify calls have returned.
            await Task.WhenAll(burst).WaitAsync(Guard);
            await queue.ChangeInterface(2, () => { }).WaitAsync(Guard);
            Check(ready.Wait(0) && !ready.Wait(0) && burst.Select((t,i) => t.Result == i).All(x => x),
                "burst signal was not retained or results changed");
            using var cancel = new CancellationTokenSource();
            var pending = queue.Submit(3, 0x81, new byte[4], 4, -1, cancel.Token);
            var address = port.Submissions.Take(Guard);
            cancel.Cancel();
            Check(port.Discards.Take(Guard) == address && !pending.IsCompleted && !ready.Wait(0), "early wake on discard");
            port.Complete(address, -104, 0);
            Check(ready.Wait(wait) && pending.IsCanceled, "cancel notification before terminal task");
            try { await pending; throw new Exception("expected cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            port.FailSubmit = true;
            var rejected = queue.Submit(3, 1, new byte[4], 4, -1, default);
            Check(ready.Wait(wait) && rejected.IsFaulted, "submission error did not wake");
            await ExpectUsb(rejected, 12);
            port.FailSubmit = false;
            var limited = queue.Submit(3, 0x81, new byte[4], 4, 250, default);
            address = port.Submissions.Take(Guard);
            Check(port.Discards.Take(Guard) == address && !ready.Wait(0), "early wake on deadline");
            port.Complete(address, -2, 0);
            Check(ready.Wait(wait) && limited.IsFaulted, "deadline did not wake");
            try { await limited; throw new Exception("expected timeout"); }
            catch (TimeoutException) { }
            var last = queue.Submit(3, 0x81, new byte[4], 4, -1, default);
            port.ReadBeforeClose = port.Submissions.Take(Guard);
            port.Disconnect();
            Check(ready.Wait(wait) && last.IsFaulted, "disconnect did not wake");
            await ExpectDisconnect(last);
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS fixed wait: early and merged signals, cancellation, error, timeout and disconnect");
    }

    private static async Task CloseDuringDirectSubmit()
    {
        var port = new Port();
        var queue = new UsbfsUrbQueue(port, direct: true);
        using var accepted = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var stopping = new ManualResetEventSlim();
        port.OnSubmit = _ =>
        {
            accepted.Set();
            Check(resume.Wait(Guard), "submit ioctl blocked");
            Check(port.CloseCount == 0, "device closed inside submit");
        };
        try
        {
            var pending = Task.Run(() => queue.Submit(3, 0x81, new byte[4], 4, -1, default));
            Check(accepted.Wait(Guard), "missing direct submit");
            var id = port.Submissions.Take(Guard);
            var close = Task.Run(() => { stopping.Set(); return queue.Stop(); });
            Check(stopping.Wait(Guard) && !close.IsCompleted, "close while submitting");
            resume.Set();
            Check(port.Discards.Take(Guard) == id && !pending.IsCompleted && !close.IsCompleted,
                "direct close must drain accepted request");
            port.Complete(id, -104, 0);
            try { await pending.WaitAsync(Guard); throw new Exception("missing close"); }
            catch (ObjectDisposedException) { }
            await close.WaitAsync(Guard);
            Check(port.CloseCount == 1 && CachedAddresses(queue).Count == 0, "direct final close");
        }
        finally { resume.Set(); await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS direct close waits for outstanding submit and final reap");
    }

    private static async Task DirectCases()
    {
        var port = new Port();
        using var polling = new ManualResetEventSlim();
        using var reaped = new ManualResetEventSlim();
        using var changing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        port.BeforeWait = polling.Set;
        var queue = new UsbfsUrbQueue(port, direct: true);
        try
        {
            Check(polling.Wait(Guard), "direct owner entered poll");
            int caller = Environment.CurrentManagedThreadId;
            port.OnReap = reaped.Set;
            port.OnSubmit = ptr =>
            {
                Check(Environment.CurrentManagedThreadId == caller && port.Wakes == 0, "direct caller and no eventfd");
                port.Complete(ptr, 0, 3);
                Check(reaped.Wait(Guard), "reap before submission returned");
            };
            var early = queue.Submit(3, 0x81, new byte[4], 4, -1, default);
            var address = port.Submissions.Take(Guard);
            Check(await early.WaitAsync(Guard) == 3, "early result");
            port.OnSubmit = null;
            port.OnReap = null;
            port.FailSubmit = true;
            var failed = queue.Submit(3, 0x81, new byte[4], 4, -1, default);
            await ExpectUsb(failed, 12);
            port.FailSubmit = false;
            Check(port.Submissions.Count == 0, "submit failure registered an URB");

            using var cancel = new CancellationTokenSource();
            port.OnSubmit = _ => cancel.Cancel();
            var stopped = queue.Submit(3, 0x81, new byte[4], 4, -1, cancel.Token);
            port.OnSubmit = null;
            Check(port.Submissions.Take(Guard) == address && port.Discards.Take(Guard) == address &&
                  !stopped.IsCompleted, "cancel during submit must reap");
            port.Complete(address, -104, 0);
            try { await stopped.WaitAsync(Guard); throw new Exception("missing direct cancellation"); }
            catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token) { }
            port.FailWake = true;
            try { _ = queue.Submit(3, 0x81, new byte[4], 4, 100, default); throw new Exception("wake succeeded"); }
            catch (IOException) { }
            port.FailWake = false;
            Check(port.Submissions.Count == 0, "failed deadline wake left a live URB");
            var timeout = queue.Submit(3, 0x81, new byte[4], 4, 250, default);
            var timed = port.Submissions.Take(Guard);
            Check(port.Discards.Take(Guard) == timed && !timeout.IsCompleted, "direct deadline didn't wake owner");
            port.Complete(timed, -2, 0);
            try { await timeout.WaitAsync(Guard); throw new Exception("missing timeout"); }
            catch (TimeoutException) when (timeout.IsFaulted) { }

            var prior = queue.Submit(3, 0x81, new byte[4], 4, -1, default, interfaceNumber: 1);
            var priorId = port.Submissions.Take(Guard);
            var change = queue.ChangeInterface(1, () =>
            {
                Check(prior.IsFaulted, "change must wait for direct reads");
                changing.Set();
                Check(release.Wait(Guard), "setter timeout");
            });
            Check(port.Discards.Take(Guard) == priorId, "direct change discard");
            port.Complete(priorId, -104, 0);
            await ExpectChange(prior);
            Check(changing.Wait(Guard), "missing setter");
            var deferred = queue.Submit(3, 0x82, new byte[4], 4, -1, default, interfaceNumber: 2);
            Check(port.Submissions.Count == 0, "submission overlapped native setter");
            release.Set();
            await change.WaitAsync(Guard);
            var next = queue.Submit(3, 0x82, new byte[4], 4, -1, default, interfaceNumber: 2);
            var firstId = port.Submissions.Take(Guard);
            var nextId = port.Submissions.Take(Guard);
            port.Complete(nextId, 0, 2);
            port.Complete(firstId, 0, 1);
            Check(await deferred.WaitAsync(Guard) == 1 && await next.WaitAsync(Guard) == 2, "deferred overtaken");

            var last = queue.Submit(3, 0x81, new byte[4], 4, -1, default);
            port.ReadBeforeClose = port.Submissions.Take(Guard);
            port.Disconnect();
            await ExpectDisconnect(last);
            Check(port.ReadBeforeClose == 0 && port.CloseCount == 1, "direct disconnect lifetime");
        }
        finally { release.Set(); await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS direct submit: early reap, rejection, cancellation, deadline, setting order, disconnect");
    }

    private static async Task BurstWake()
    {
        // Stop at the boundary between observing an empty queue and entering poll.
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var port = new Port { BeforeWait = () => { entered.Set(); Check(resume.Wait(Guard), "wait release"); } };
        var queue = new UsbfsUrbQueue(port);
        try
        {
            Check(entered.Wait(Guard), "owner about to wait");
            var requests = Enumerable.Range(0, 130).Select(_ =>
                queue.Submit(3, 0x81, new byte[4], 4, -1, default)).ToArray();
            Check(port.Wakes == 1, "one notification for the whole burst");
            port.BeforeWait = null;
            resume.Set();
            // No completions, timeouts, or extra signals may help the owner cross
            // the two 64-entry budget boundaries.
            var ids = requests.Select(_ => port.Submissions.Take(Guard)).ToArray();
            Check(ids.Distinct().Count() == requests.Length, "in-flight address collision");
            for (int i = ids.Length - 1; i >= 0; i--) port.Complete(ids[i], 0, i % 5);
            var lengths = await Task.WhenAll(requests).WaitAsync(Guard);
            Check(lengths.Select((n, i) => n == i % 5).All(ok => ok), "out-of-order attribution");
            Check(CachedAddresses(queue).Count == 64, "retained storage must be bounded after a burst");
            var next = queue.Submit(3, 0x82, new byte[2], 2, -1, default);
            var reused = port.Submissions.Take(Guard);
            Check(ids.Contains(reused), "new wave did not reuse an idle URB");
            port.Complete(reused, 0, 1);
            Check(await next.WaitAsync(Guard) == 1, "empty queue not rearmed");
        }
        finally { resume.Set(); await queue.Stop().WaitAsync(Guard); }
        Check(CachedAddresses(queue).Count == 0, "close retained idle storage");
        Console.WriteLine("PASS one wake spans 130 admissions, out-of-order reap and rearm");
    }

    // Only inspect the cache after every request has reached its terminal Task.
    // Keep inspection and counters off the production hot path.
    private static HashSet<nint> CachedAddresses(UsbfsUrbQueue queue)
    {
        const System.Reflection.BindingFlags flags =
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var cache = (System.Collections.IEnumerable)typeof(UsbfsUrbQueue).GetField("spare", flags)!.GetValue(queue)!;
        var ids = new HashSet<nint>();
        foreach (object item in cache)
        {
            var id = (nint)item.GetType().GetField("Address", flags)!.GetValue(item)!;
            Check(id != 0 && ids.Add(id), "missing or aliased cached URB");
        }
        return ids;
    }

    private static async Task QueueReuse()
    {
        var port = new Port();
        var queue = new UsbfsUrbQueue(port);
        try
        {
            using var old = new CancellationTokenSource();
            var prior = SubmitTracked(queue, old.Token);
            var address = port.Submissions.Take(Guard);
            port.Complete(address, 0, 47);
            Check(await prior.Task.WaitAsync(Guard) == 47, "initial result");
            GC.Collect();
            Check(!prior.Buffer.IsAlive, "idle request still roots caller buffer");
            port.FailWake = true;
            try { _ = queue.Submit(3, 1, new byte[2], 2, -1, old.Token); throw new Exception("missing wake failure"); }
            catch (IOException) { }
            port.FailWake = false;
            using var current = new CancellationTokenSource();
            var next = queue.Submit(3, 0x81, new byte[2], 2, -1, current.Token);
            Check(port.Submissions.Take(Guard) == address && !ReferenceEquals(prior.Task, next), "storage vs task identity");
            port.CheckReset(address);
            old.Cancel();
            current.Cancel();
            Check(port.Discards.Take(Guard) == address && !next.IsCompleted, "discard is not retirement");
            var other = queue.Submit(3, 0x82, new byte[1], 1, -1, default);
            var second = port.Submissions.Take(Guard);
            Check(second != address, "reused before reap");
            port.Complete(address, -104, 0);
            try { await next.WaitAsync(Guard); throw new Exception("missing cancellation"); }
            catch (OperationCanceledException e) when (e.CancellationToken == current.Token) { }
            using var finalToken = new CancellationTokenSource();
            var last = queue.Submit(3, 0x81, new byte[2], 2, -1, finalToken.Token);
            Check(port.Submissions.Take(Guard) == address, "retired canceled request not reused");
            port.CheckReset(address);
            finalToken.Cancel();
            Check(port.Discards.Take(Guard) == address, "stale discard flag");
            port.Complete(address, 0, 2);
            port.Complete(second, 0, 1);
            Check(await last.WaitAsync(Guard) == 2 && await other.WaitAsync(Guard) == 1 &&
                  await prior.Task == 47 && next.IsCanceled && port.Submissions.Count == 0, "stale result or failed wake leaked");
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS recycled URB lifetime, failed wake, buffer release, old result and token isolation");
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

    private static async Task AlternateCases()
    {
        var port = new Port();
        var queue = new UsbfsUrbQueue(port);
        using var blocked = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            // Pause the owner inside an unrelated submit. More than a whole dispatch
            // budget of old work must be rejected, never submitted under the new setting.
            port.BeforeSubmit = () => { blocked.Set(); Check(release.Wait(Guard), "release submit"); };
            var other = queue.Submit(3, 0x81, new byte[8], 8, -1, default, interfaceNumber: 1);
            Check(blocked.Wait(Guard), "owner reached submit");
            var old = Enumerable.Range(0, 70).Select(_ =>
                queue.Submit(1, 0x85, new byte[8], 8, -1, default, interfaceNumber: 0)).ToArray();
            var change = queue.ChangeInterface(0, () => Check(old.All(r => r.IsFaulted), "all queued tasks retired"));
            try
            {
                _ = queue.Submit(3, 0x85, new byte[8], 8, -1, default, interfaceNumber: 0);
                throw new Exception("new request admitted during drain");
            }
            catch (InvalidOperationException) { }
            port.BeforeSubmit = null;
            release.Set();
            await change.WaitAsync(Guard);
            foreach (var read in old) await ExpectChange(read);
            nint otherAddress = port.Submissions.Take(Guard);
            Check(port.Submissions.Count == 0 && port.Discards.Count == 0 && !other.IsCompleted, "interface isolation");

            // Two already accepted target requests. The SET_INTERFACE callback must not
            // run on DISCARD, and a successful late completion must win its race.
            var one = queue.Submit(1, 0x85, new byte[8], 8, -1, default, interfaceNumber: 0);
            var two = queue.Submit(2, 0, new byte[8], 0, -1, default, interfaceNumber: 0);
            nint first = port.Submissions.Take(Guard), second = port.Submissions.Take(Guard);
            var changeAfterReap = queue.ChangeInterface(0, () =>
                Check(one.IsCompletedSuccessfully && two.IsFaulted, "change before terminal completions"));
            var discarded = new[] { port.Discards.Take(Guard), port.Discards.Take(Guard) };
            Check(discarded.Contains(first) && discarded.Contains(second), "wrong discard target");
            port.Complete(second, -2, 0);
            await ExpectChange(two);
            Check(!changeAfterReap.IsCompleted, "still waiting for first URB");
            port.Complete(otherAddress, 0, 5);
            Check(await other.WaitAsync(Guard) == 5, "unrelated request stalled during drain");
            port.Complete(first, 0, 4);
            await changeAfterReap.WaitAsync(Guard);
            Check(await one == 4, "success lost to setting change");
            await ExpectUsb(queue.ChangeInterface(0, () => throw UsbException.LinuxError("SET_INTERFACE", 32)), 32);
            await queue.ChangeInterface(0, () => { }).WaitAsync(Guard);

            var last = queue.Submit(1, 0x85, new byte[8], 8, -1, default, interfaceNumber: 0);
            nint address = port.Submissions.Take(Guard);
            int applied = 0;
            var interrupted = queue.ChangeInterface(0, () => applied++);
            Check(port.Discards.Take(Guard) == address, "close race discard");
            Task close = queue.Stop();
            port.Complete(address, -104, 0);
            await close.WaitAsync(Guard);
            await ExpectChange(last);
            try { await interrupted.WaitAsync(Guard); throw new Exception("applied after close"); }
            catch (ObjectDisposedException) { }
            Check(applied == 0 && port.CloseCount == 1, "close won before native switch");
        }
        finally { release.Set(); await queue.Stop().WaitAsync(Guard); }
        port = new Port();
        queue = new UsbfsUrbQueue(port);
        using var applyEntered = new ManualResetEventSlim();
        using var applyReturn = new ManualResetEventSlim();
        try
        {
            var changing = queue.ChangeInterface(0, () =>
            {
                applyEntered.Set();
                Check(applyReturn.Wait(Guard), "release setter");
            });
            Check(applyEntered.Wait(Guard), "setter entered");
            var close = queue.Stop();
            Check(!changing.IsCompleted && !close.IsCompleted && port.CloseCount == 0, "close raced active setter");
            applyReturn.Set();
            await Task.WhenAll(changing, close).WaitAsync(Guard);
            Check(port.CloseCount == 1, "fd closed once after setter");
        }
        finally { applyReturn.Set(); await queue.Stop().WaitAsync(Guard); }

        port = new Port();
        queue = new UsbfsUrbQueue(port);
        try
        {
            var lost = queue.Submit(1, 0x85, new byte[8], 8, -1, default, interfaceNumber: 0);
            nint address = port.Submissions.Take(Guard);
            int applied = 0;
            var changing = queue.ChangeInterface(0, () => applied++);
            Check(port.Discards.Take(Guard) == address, "disconnect discard");
            port.Disconnect();
            await ExpectDisconnect(changing);
            await ExpectDisconnect(lost);
            Check(applied == 0 && port.CloseCount == 1, "setter suppressed on disconnect");
        }
        finally { await queue.Stop().WaitAsync(Guard); }
        Console.WriteLine("PASS runtime setting: backlog, drain/reap, unrelated interface, late success, switch failure, close and disconnect");
    }

    private static async Task ExpectChange(Task task)
    {
        try { await task.WaitAsync(Guard); throw new Exception("missing interface change error"); }
        catch (UsbException ex) when (ex.Error == UsbError.InterfaceChanged) { }
    }

    private static async Task ExpectDisconnect(Task task)
    {
        try { await task.WaitAsync(Guard); }
        catch (UsbException ex) when (ex.Error == UsbError.DeviceDisconnected &&
            ex.NativeErrorSource == UsbNativeErrorSource.None && ex.NativeErrorCode == 0) { return; }
        throw new Exception("expected disconnect without fabricated errno");
    }

    private static async Task<UsbException> ExpectUsb(Task task, int errno)
    {
        try { await task.WaitAsync(Guard); }
        catch (UsbException ex) when (ex.NativeErrorCode == errno) { return ex; }
        throw new Exception($"expected errno {errno}");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private sealed class Port : IUsbfsUrbPort
    {
        internal readonly TimedQueue Submissions = new(), Discards = new();
        private readonly ConcurrentQueue<nint> ready = new();
        private readonly AutoResetEvent signal = new(false);
        internal volatile bool FailSubmit, RaceDiscard, FailWake;
        internal int Wakes;
        internal Action? BeforeWait;
        private volatile bool disconnected;
        internal nint ReadBeforeClose;
        internal int CloseCount;
        internal Action? BeforeSubmit;
        internal Action<nint>? OnSubmit;
        internal Action<nint>? OnDiscard;
        internal Action? OnReap;
        public void Submit(nint address)
        {
            BeforeSubmit?.Invoke();
            if (FailSubmit) throw UsbException.LinuxError("fake submit", 12);
            Submissions.Add(address);
            OnSubmit?.Invoke(address);
        }
        public void Discard(nint address)
        {
            bool race = RaceDiscard;
            Discards.Add(address);
            OnDiscard?.Invoke(address);
            if (race) throw UsbException.LinuxError("fake discard", 22);
        }
        public nint Reap()
        {
            if (!ready.TryDequeue(out nint address)) return 0;
            OnReap?.Invoke();
            return address;
        }
        public bool Wait(int milliseconds) { BeforeWait?.Invoke(); signal.WaitOne(milliseconds); return disconnected; }
        public void Wake()
        {
            if (FailWake) throw new IOException("injected eventfd failure");
            Interlocked.Increment(ref Wakes);
            signal.Set();
        }
        internal unsafe void CheckReset(nint address)
        {
            var urb = (UsbfsUrb*)address;
            Check(urb->Status == 0 && urb->ActualLength == 0 && urb->Endpoint == 0x81 &&
                  urb->BufferLength == 2 && urb->Buffer != 0, "reused URB fields");
        }
        internal void Disconnect() { disconnected = true; Wake(); }
        internal unsafe void Complete(nint address, int status, int count)
        {
            var urb = (UsbfsUrb*)address;
            urb->Status = status; urb->ActualLength = count;
            ready.Enqueue(address); Wake();
        }
        internal unsafe void SetPipeByte(nint address, byte value)
        {
            var urb = (UsbfsUrb*)address;
            Check(urb->BufferLength == 2, "slice transfer length");
            *(byte*)urb->Buffer = value;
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
