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
    private readonly Dictionary<nint, Request> pending = new(); // owner thread only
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

    internal UsbfsUrbQueue(IUsbfsUrbPort port)
    {
        this.port = port;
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
            if (change is { } active && interfaceNumber == active.Number)
                throw new InvalidOperationException("Interface setting change in progress.");
            var item = new Request(type, endpoint, data, payloadLength,
                timeoutMs < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMs, token, controlDestination, interfaceNumber, pinnedAddress);
            // A late callback only wakes the owner; it never carries a reusable URB address.
            item.Registration = token.UnsafeRegister(static state => ((UsbfsUrbQueue)state!).Signal(), this);
            // Wake under the same gate as dequeue. A failed wake must never leave a
            // borrowed buffer in the queue after its caller observes an exception.
            try
            {
                // The owner can block only after observing an empty queue under
                // this gate. Hitting the submission budget forces a zero-time
                // poll. Cancellation, change and stop still wake independently.
                if (queued.Count == 0) port.Wake();
                queued.Enqueue(item);
            }
            catch { item.Registration.Unregister(); throw; }
            return item.Completion.Task;
        }
    }

    internal Task ChangeInterface(byte number, Action apply)
    {
        lock (gate)
        {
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
                bool backlog = SubmitQueued(out bool closing, out var barrier);
                int wait = DiscardStopped(closing, barrier);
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
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            lock (gate) { stopping = true; closed = true; fault = failure; }
            // All ioctls have returned on this owner and no other code borrows this fd
            // once it enters async mode. Final close drops outstanding kernel requests.
            port.CloseDevice();
            var error = failure ?? new ObjectDisposedException(nameof(UsbfsUrbQueue));
            foreach (var item in pending.Values) item.Fail(error);
            pending.Clear();
            while (queued.TryDequeue(out var item)) item.Fail(error);
            change?.Completion.SetException(error);
            change = null;
            port.Dispose();
            stopped.SetResult();
        }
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
            if (reason != StopReason.None) { item.FailFor(reason); continue; }
            try
            {
                item.Prepare();
                pending.Add(item.Address, item);
                try { port.Submit(item.Address); }
                catch { pending.Remove(item.Address); throw; } // submit failure means no kernel ownership
            }
            catch (Exception ex) { item.Fail(ex); }
        }
        return true;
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
        bool draining = pending.Values.Any(item => item.InterfaceNumber == barrier.Number);
        lock (gate)
        {
            if (stopping) return 0; // the close path resolves the change after retiring all requests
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
            if (!pending.Remove(address, out var item)) throw new InvalidDataException("Unknown completed usbfs URB.");
            item.Finish();
        }
        return true;
    }

    private sealed unsafe class Request(byte type, byte endpoint, ReadOnlyMemory<byte> data, int payloadLength,
        long deadline, CancellationToken token, Memory<byte> controlDestination, byte? interfaceNumber, nint pinnedAddress)
    {
        internal readonly byte? InterfaceNumber = interfaceNumber;
        internal readonly TaskCompletionSource<int> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long Deadline = deadline;
        internal CancellationTokenRegistration Registration;
        internal StopReason Discarded;
        internal nint Address;
        private MemoryHandle pin;

        internal StopReason Stop(bool closing, Change? barrier) =>
            token.IsCancellationRequested ? StopReason.Cancel :
            closing ? StopReason.Close :
            Environment.TickCount64 >= Deadline ? StopReason.Timeout :
            barrier is not null && InterfaceNumber == barrier.Number ? StopReason.Change : StopReason.None;

        internal void Prepare()
        {
            // Only array-backed memory is pinned here. User Pin/Unpin never run on this owner.
            if (pinnedAddress == 0) pin = data.Pin();
            var urb = (UsbfsUrb*)NativeMemory.AllocZeroed((nuint)sizeof(UsbfsUrb));
            Address = (nint)urb;
            urb->Type = type;
            urb->Endpoint = endpoint;
            urb->Buffer = pinnedAddress != 0 ? pinnedAddress : (nint)pin.Pointer;
            urb->BufferLength = data.Length;
        }

        private void Free()
        {
            Registration.Unregister();
            NativeMemory.Free((void*)Address);
            pin.Dispose();
        }

        internal void Fail(Exception error)
        {
            Free();
            if (error is UsbException { PipeId: null } usb)
                error = UsbException.LinuxError(usb.Operation, usb.NativeErrorCode, endpoint, usb.BytesTransferred, usb.Error);
            Completion.SetException(error);
        }

        internal void FailFor(StopReason reason, int bytesTransferred = 0, int nativeStatus = 0)
        {
            Free();
            if (bytesTransferred == 0 && reason == StopReason.Cancel) { Completion.SetCanceled(token); return; }
            Exception error = reason switch
            {
                StopReason.Cancel => new OperationCanceledException("usbfs URB canceled.", token),
                StopReason.Timeout => new TimeoutException("usbfs URB deadline elapsed."),
                StopReason.Change => UsbException.LinuxError("SET_INTERFACE", -nativeStatus, endpoint,
                    nativeStatus == 0 ? null : bytesTransferred, UsbError.InterfaceChanged),
                _ => new ObjectDisposedException(nameof(UsbfsUrbQueue))
            };
            if (bytesTransferred > 0) error.Data["BytesTransferred"] = bytesTransferred;
            if (reason == StopReason.Cancel)
            {
                var builder = System.Runtime.CompilerServices.AsyncTaskMethodBuilder<int>.Create();
                builder.SetException(error);
                Completion.SetFromTask(builder.Task);
            }
            else Completion.SetException(error);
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
                Free();
                Completion.SetResult(count);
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
