using System.Buffers;
using System.Runtime.InteropServices;

namespace UsbSharp.Linux;

internal sealed class UsbfsUrbQueue
{
    private const int Budget = 64;
    private enum StopReason { None, Cancel, Timeout, Close, Change }
    private readonly IUsbfsUrbPort port;
    private readonly object gate = new();
    private readonly Queue<Request> queued = new();
    // Owner-only by default. Direct mode serializes admission and table access
    // with gate, but never holds gate over poll or the native interface setter.
    private readonly Dictionary<nint, Request> pending = new();
    private readonly bool direct;
    private readonly UsbfsCompletionSignal? completionSignal;
    private readonly Thread? inlineOwner;
    internal bool IsInlineOwner => inlineOwner == Thread.CurrentThread;
    // Bound only idle storage. The number of admitted requests is not capped.
    private readonly Stack<Request> spare = new(Budget);
    // Normally cancel/close retires via reap. If the owner cannot collect after a
    // bounded shutdown grace period, close the private fd before retiring anything.
    private long shutdownDeadline = long.MaxValue;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Serialized by gate. The owner alone inspects pending and calls the native setter.
    private sealed class Change(byte number, Action apply)
    {
        internal readonly byte Number = number;
        internal readonly Action Apply = apply;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long Deadline = Environment.TickCount64 + 2000;
    }
    private Change? change;
    private bool stopping;
    private bool closed;
    private Exception? fault;

    internal UsbfsUrbQueue(IUsbfsUrbPort port, bool direct = false, UsbfsCompletionSignal? completionSignal = null,
        bool inline = false)
    {
        this.port = port;
        this.direct = direct || inline;
        this.completionSignal = completionSignal;
        if (inline)
        {
            inlineOwner = Thread.CurrentThread;
            return;
        }
        try { new Thread(Run) { IsBackground = true, Name = "UsbSharp usbfs" }.Start(); }
        catch { port.Dispose(); throw; }
    }

    internal Task<int> Submit(byte type, byte endpoint, byte[] data, int payloadLength, int timeoutMs,
        CancellationToken token, byte[]? controlDestination = null, byte? interfaceNumber = null)
        => SubmitMemory(type, endpoint, data, payloadLength, timeoutMs, token, controlDestination, interfaceNumber);

    internal Task<int> SubmitMemory(byte type, byte endpoint, ReadOnlyMemory<byte> data, int payloadLength, int timeoutMs,
        CancellationToken token, Memory<byte> controlDestination = default, byte? interfaceNumber = null,
        nint pinnedAddress = 0)
    {
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        lock (gate)
        {
            if (stopping) return Task.FromException<int>(fault ?? new ObjectDisposedException(nameof(UsbfsUrbQueue)));
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            CheckChange(interfaceNumber);
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            Accept(new(completion, default), type, endpoint, data, payloadLength, timeoutMs, token,
                controlDestination, interfaceNumber, pinnedAddress);
            return completion.Task;
        }
    }

    internal UsbfsReceipt SubmitReceipt(UsbfsResultSlot slot, byte type, byte endpoint, ReadOnlyMemory<byte> buffer,
        int timeoutMs, CancellationToken token, byte interfaceNumber)
    {
        ArgumentNullException.ThrowIfNull(slot);
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        lock (gate)
        {
            if ((completionSignal is null && inlineOwner is null) || !direct)
                throw new InvalidOperationException("Receipts require direct submission and a single consumer.");
            CheckChange(interfaceNumber);
            var receipt = slot.Reserve();
            try
            {
                if (stopping) receipt.Publish(0, fault ?? new ObjectDisposedException(nameof(UsbfsUrbQueue)));
                else if (token.IsCancellationRequested) receipt.Cancel(token);
                else if (buffer.IsEmpty && (endpoint & 0x80) != 0) receipt.Publish(0);
                else
                {
                    Accept(new(null, receipt), type, endpoint, buffer, buffer.Length, timeoutMs, token,
                        default, interfaceNumber, 0);
                    return receipt;
                }
            }
            catch (Exception ex) { receipt.Publish(0, ex); }
            completionSignal?.Notify();
            return receipt;
        }
    }

    private void CheckChange(byte? number)
    {
        if (inlineOwner is not null && !IsInlineOwner)
            throw new InvalidOperationException("Only the inline USB owner may submit.");
        if (change is { } active && number == active.Number)
            throw new InvalidOperationException("Interface setting change in progress.");
    }

    // Under gate. Only failures before kernel ownership escape this method.
    private void Accept(Completion completion, byte type, byte endpoint, ReadOnlyMemory<byte> data,
        int payloadLength, int timeoutMs, CancellationToken token, Memory<byte> controlDestination,
        byte? interfaceNumber, nint pinnedAddress)
    {
        var item = spare.TryPop(out var cached) ? cached : new Request(this);
        // Don't overtake submissions deferred during a setting change.
        bool submitHere = direct && change is null && queued.Count == 0;
        try
        {
            item.Bind(completion, type, endpoint, data, payloadLength,
                timeoutMs < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMs, token,
                controlDestination, interfaceNumber, pinnedAddress);
            if (submitHere)
            {
                if (timeoutMs >= 0) port.Wake();
            }
            else
            {
                if (queued.Count == 0) port.Wake();
                queued.Enqueue(item);
            }
        }
        catch { item.Retire(); throw; }
        if (submitHere) Start(item, item.Stop(false, null));
    }

    internal Task ChangeInterface(byte number, Action apply)
    {
        lock (gate)
        {
            if (IsInlineOwner) throw new InvalidOperationException("Request a setting change from outside the owner.");
            if (stopping) return Task.FromException(fault ?? new ObjectDisposedException(nameof(UsbfsUrbQueue)));
            if (change is not null) throw new InvalidOperationException("Another setting change is pending.");
            var operation = new Change(number, apply);
            port.Wake();
            change = operation;
            return operation.Completion.Task;
        }
    }

    private void Signal() { lock (gate) if (!closed) port.Wake(); }

    internal Task Stop()
    {
        lock (gate)
        {
            if (!stopping)
            {
                stopping = true;
                Volatile.Write(ref shutdownDeadline, Environment.TickCount64 + 2000);
                port.Wake();
            }
            return stopped.Task;
        }
    }

    // The experiment runs synchronous application code on the current dedicated
    // thread. Final cleanup cannot depend on the caller returning to Pump.
    private bool running, pumping;
    private long nextDeadline = long.MaxValue;

    internal void RunInline(Action<UsbfsUrbQueue> consume)
    {
        if (!IsInlineOwner || running || closed) throw new InvalidOperationException("Invalid owner or recursive run.");
        running = true;
        try { consume(this); }
        finally
        {
            running = false;
            if (!closed)
            {
                try { _ = Stop(); }
                finally { Run(); }
            }
        }
    }

    // One bounded pass. Submission on this same thread cannot race with REAP.
    // Other threads only signal cancellation, stop or a setting barrier.
    internal void Pump(int milliseconds)
    {
        if (!IsInlineOwner || !running || pumping) throw new InvalidOperationException("Invalid owner or recursive pump.");
        if (milliseconds < 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        if (closed) throw fault ?? new ObjectDisposedException(nameof(UsbfsUrbQueue));
        pumping = true;
        try
        {
            int timeout = (int)Math.Clamp(nextDeadline - Environment.TickCount64, 0, milliseconds);
            if (port.Wait(timeout))
            {
                lock (gate) stopping = true;
                while (ReapReady()) { }
                throw UsbException.LinuxError("usbfs disconnect", 0, reason: UsbError.DeviceDisconnected);
            }
            bool more = ReapReady();
            bool backlog = SubmitQueued(out bool closing, out var barrier);
            if (closing)
            {
                Run();
                return;
            }
            int wait = DiscardStopped(false, barrier);
            if (barrier is not null) wait = AdvanceChange(barrier, wait);
            nextDeadline = more || backlog ? 0 : wait < 0 ? long.MaxValue : Environment.TickCount64 + wait;
        }
        catch (Exception error) when (!closed)
        {
            CloseOwner(error);
        }
        finally { pumping = false; }
    }

    private void Run()
    {
        Exception? failure = null;
        try
        {
            bool disconnect = false;
            while (true)
            {
                bool more = ReapReady();
                if (disconnect)
                {
                    if (more) continue;
                    throw UsbException.LinuxError("usbfs disconnect", 0, reason: UsbError.DeviceDisconnected);
                }
                bool closing, backlog;
                Change? barrier;
                int wait;
                if (direct)
                {
                    lock (gate)
                    {
                        backlog = SubmitQueued(out closing, out barrier);
                        wait = DiscardStopped(closing, barrier);
                    }
                }
                else
                {
                    backlog = SubmitQueued(out closing, out barrier);
                    wait = DiscardStopped(closing, barrier);
                }
                if (!closing && barrier is not null)
                    wait = AdvanceChange(barrier, wait);
                if (closing)
                {
                    if (pending.Count == 0 && !backlog) break;
                    long remaining = Volatile.Read(ref shutdownDeadline) - Environment.TickCount64;
                    if (remaining <= 0) break;
                    wait = wait < 0 ? (int)remaining : Math.Min(wait, (int)remaining);
                }
                disconnect = port.Wait(more || backlog ? 0 : wait);
                if (disconnect && direct)
                {
                    // No new caller-side submissions while the last completions drain.
                    lock (gate) stopping = true;
                }
            }
        }
        catch (Exception ex) { failure = ex; }
        finally { CloseOwner(failure); }
    }

    private void CloseOwner(Exception? failure)
    {
        lock (gate) { stopping = true; closed = true; fault = failure; }
        // Last close is the fallback ownership boundary for unreapable requests.
        port.CloseDevice();
        var error = failure ?? new ObjectDisposedException(nameof(UsbfsUrbQueue));
        foreach (var item in pending.Values) item.Fail(error);
        pending.Clear();
        while (queued.TryDequeue(out var item)) item.Fail(error);
        while (spare.TryPop(out var cached)) cached.ReleaseStorage();
        change?.Completion.SetException(error);
        change = null;
        port.Dispose();
        stopped.SetResult();
    }

    private bool SubmitQueued(out bool closing, out Change? barrier)
    {
        closing = false;
        barrier = null;
        for (int i = 0; i < Budget; i++)
        {
            Request? item;
            StopReason reason;
            lock (gate)
            {
                closing = stopping;
                barrier = change;
                if (!queued.TryDequeue(out item)) return false;
                reason = item.Stop(closing, barrier);
            }
            Start(item, reason);
        }
        return true;
    }

    private void Start(Request item, StopReason reason)
    {
        if (reason != StopReason.None) { item.FailFor(reason); return; }
        try
        {
            item.Prepare();
            pending.Add(item.Address, item);
            try { port.Submit(item.Address); }
            catch { pending.Remove(item.Address); throw; } // submit failure means no kernel ownership
        }
        catch (Exception ex) { item.Fail(ex); }
    }

    private int DiscardStopped(bool closing, Change? barrier)
    {
        long nearest = long.MaxValue;
        foreach (var item in pending.Values)
        {
            if (item.Discarded != StopReason.None) continue;
            var reason = item.Stop(closing, barrier);
            if (reason == StopReason.None) { nearest = Math.Min(nearest, item.Deadline); continue; }
            item.Discarded = reason;
            try { port.Discard(item.Address); }
            catch (UsbException ex) when (ex.NativeErrorCode is 19 or 22) { } // disconnected or already completed; still reap
        }
        return nearest == long.MaxValue ? -1 : (int)Math.Clamp(nearest - Environment.TickCount64, 0, int.MaxValue);
    }

    private int AdvanceChange(Change barrier, int wait)
    {
        lock (gate)
        {
            if (stopping) return 0; // the close path resolves the change after retiring all requests
            bool draining = pending.Values.Any(item => item.InterfaceNumber == barrier.Number);
            // The submission budget may have left old requests queued. None can
            // join this interface while its change is registered.
            if (draining || queued.Any(item => item.InterfaceNumber == barrier.Number))
            {
                long left = barrier.Deadline - Environment.TickCount64;
                if (left <= 0) throw new TimeoutException("Failed to drain usbfs before SET_INTERFACE.");
                return wait < 0 ? (int)left : Math.Min((int)left, wait);
            }
            // The change is committed here. A later Stop waits for this owner thread.
        }

        Exception? error = null;
        try { barrier.Apply(); }
        catch (Exception ex) { error = ex; }
        lock (gate) change = null;
        if (error is null) barrier.Completion.SetResult();
        else barrier.Completion.SetException(error);
        return 0; // poll again and recompute transfer deadlines after the synchronous ioctl
    }

    private bool ReapReady()
    {
        for (int i = 0; i < Budget; i++)
        {
            nint address = port.Reap();
            if (address == 0) return false;
            Request item;
            if (direct && inlineOwner is null)
            {
                // REAP can return before the submitting ioctl returns. Hold off
                // retirement and reuse until the submitter leaves gate.
                lock (gate) item = RemoveCompleted(address);
            }
            else item = RemoveCompleted(address);
            item.Finish();
        }
        return true;
    }

    private Request RemoveCompleted(nint address) => pending.Remove(address, out var item) ? item :
        throw new InvalidDataException("Unknown completed usbfs URB.");

    // Detached before publication, so reuse of the request cannot alias a result.
    private readonly struct Completion(TaskCompletionSource<int>? task, UsbfsReceipt receipt)
    {
        internal void SetResult(int count)
        {
            if (task is not null) task.SetResult(count);
            else receipt.Publish(count);
        }

        internal void SetException(Exception error)
        {
            if (task is not null) task.SetException(error);
            else receipt.Publish(0, error);
        }

        internal void SetCanceled(CancellationToken token, OperationCanceledException? error = null)
        {
            // Keep cancellation metadata on partial transfers. For a zero-byte
            // cancellation defer constructing the exception until consumption.
            if (task is null && error is null) receipt.Cancel(token);
            else if (task is null) receipt.Publish(0, error);
            else if (error is null) task.SetCanceled(token);
            else
            {
                var builder = System.Runtime.CompilerServices.AsyncTaskMethodBuilder<int>.Create();
                builder.SetException(error);
                task.SetFromTask(builder.Task);
            }
        }
    }

    private sealed unsafe class Request(UsbfsUrbQueue owner)
    {
        internal byte? InterfaceNumber;
        internal long Deadline;
        internal StopReason Discarded;
        internal nint Address;
        private Completion completion;
        private byte type, endpoint;
        private ReadOnlyMemory<byte> data;
        private int payloadLength;
        private CancellationToken token;
        private CancellationTokenRegistration registration;
        private Memory<byte> controlDestination;
        private nint pinnedAddress;
        private MemoryHandle pin;

        internal void Bind(Completion source, byte type, byte endpoint, ReadOnlyMemory<byte> data,
            int payloadLength, long deadline, CancellationToken token, Memory<byte> controlDestination,
            byte? interfaceNumber, nint pinnedAddress)
        {
            completion = source;
            this.type = type;
            this.endpoint = endpoint;
            this.data = data;
            this.payloadLength = payloadLength;
            Deadline = deadline;
            this.token = token;
            this.controlDestination = controlDestination;
            InterfaceNumber = interfaceNumber;
            this.pinnedAddress = pinnedAddress;
            Discarded = StopReason.None;
            // Late callbacks may only wake the owner, never inspect a recycled slot.
            registration = token.UnsafeRegister(static state => ((UsbfsUrbQueue)state!).Signal(), owner);
        }

        internal StopReason Stop(bool closing, Change? barrier) =>
            token.IsCancellationRequested ? StopReason.Cancel :
            closing ? StopReason.Close :
            Environment.TickCount64 >= Deadline ? StopReason.Timeout :
            barrier is not null && InterfaceNumber == barrier.Number ? StopReason.Change : StopReason.None;

        internal void Prepare()
        {
            // Only array-backed memory is pinned here. User Pin/Unpin never run on this owner.
            if (pinnedAddress == 0) pin = data.Pin();
            if (Address == 0) Address = (nint)NativeMemory.Alloc((nuint)sizeof(UsbfsUrb));
            *(UsbfsUrb*)Address = new UsbfsUrb
            {
                Type = type, Endpoint = endpoint,
                Buffer = pinnedAddress != 0 ? pinnedAddress : (nint)pin.Pointer,
                BufferLength = data.Length
            };
        }

        internal void ReleaseStorage()
        {
            NativeMemory.Free((void*)Address);
            Address = 0;
        }

        // Only before successful SUBMIT, after matching REAP, or after the final fd close.
        // Publish through the detached source. Never access request fields after Retire.
        internal Completion Retire()
        {
            var result = completion;
            registration.Unregister();
            pin.Dispose();
            pin = default;
            registration = default;
            completion = default;
            token = default;
            controlDestination = default;
            data = default;
            pinnedAddress = 0;
            lock (owner.gate)
            {
                if (!owner.stopping && owner.spare.Count < Budget) owner.spare.Push(this);
                else ReleaseStorage();
            }
            return result;
        }

        internal void Fail(Exception error)
        {
            if (error is UsbException { PipeId: null } usb)
                error = UsbException.LinuxError(usb.Operation, usb.NativeErrorCode, endpoint, usb.BytesTransferred, usb.Error);
            var signal = owner.completionSignal;
            Retire().SetException(error);
            signal?.Notify();
        }

        internal void FailFor(StopReason reason, int bytesTransferred = 0, int nativeStatus = 0)
        {
            var signal = owner.completionSignal;
            if (bytesTransferred == 0 && reason == StopReason.Cancel)
            {
                var original = token;
                Retire().SetCanceled(original);
                signal?.Notify();
                return;
            }
            Exception error = reason switch
            {
                StopReason.Cancel => new OperationCanceledException("usbfs URB canceled.", token),
                StopReason.Timeout => new TimeoutException("usbfs URB deadline elapsed."),
                StopReason.Change => UsbException.LinuxError("SET_INTERFACE", -nativeStatus, endpoint,
                    nativeStatus == 0 ? null : bytesTransferred, UsbError.InterfaceChanged),
                _ => new ObjectDisposedException(nameof(UsbfsUrbQueue))
            };
            if (bytesTransferred > 0) error.Data["BytesTransferred"] = bytesTransferred;
            if (error is OperationCanceledException canceled) Retire().SetCanceled(canceled.CancellationToken, canceled);
            else Retire().SetException(error);
            signal?.Notify();
        }

        private void CopyControl(int count)
        {
            if (!controlDestination.IsEmpty) data.Span.Slice(8, count).CopyTo(controlDestination.Span);
        }

        internal void Finish()
        {
            // Only read these fields after the REAP returned this exact pointer.
            var urb = (UsbfsUrb*)Address;
            int status = urb->Status, count = urb->ActualLength;
            if ((uint)count > (uint)payloadLength || status > 0 || status == int.MinValue)
                Fail(new InvalidDataException("Invalid usbfs URB completion."));
            else if (status == 0)
            {
                CopyControl(count);
                var signal = owner.completionSignal;
                Retire().SetResult(count);
                signal?.Notify();
            }
            else if ((status is -2 or -104) && Discarded != StopReason.None)
            {
                CopyControl(count);
                FailFor(Discarded, count, status);
            }
            else
            {
                CopyControl(count);
                Fail(UsbException.LinuxError("usbfs URB completion", -status, endpoint, count));
            }
        }
    }
}
