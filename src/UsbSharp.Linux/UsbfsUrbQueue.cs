using System.Buffers;
using System.Runtime.InteropServices;

namespace UsbSharp.Linux;

internal sealed class UsbfsUrbQueue
{
    private const int Budget = 64;
    private enum StopReason { None, Cancel, Timeout, Close }
    private readonly IUsbfsUrbPort port;
    private readonly object gate = new();
    private readonly Queue<Request> queued = new();
    private readonly Dictionary<nint, Request> pending = new(); // owner thread only
    // Normally cancel/close retires via reap. If the owner cannot collect after a
    // bounded shutdown grace period, close the private fd before retiring anything.
    private long shutdownDeadline = long.MaxValue;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool stopping;
    private bool closed;
    private Exception? fault;

    internal UsbfsUrbQueue(IUsbfsUrbPort port)
    {
        this.port = port;
        try { new Thread(Run) { IsBackground = true, Name = "UsbSharp usbfs" }.Start(); }
        catch { port.Dispose(); throw; }
    }

    internal Task<int> Submit(byte type, byte endpoint, byte[] data, int payloadLength, int timeoutMs, CancellationToken token, byte[]? controlDestination = null)
    {
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        lock (gate)
        {
            if (stopping) return Task.FromException<int>(fault ?? new ObjectDisposedException(nameof(UsbfsUrbQueue)));
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            var item = new Request(type, endpoint, data, payloadLength,
                timeoutMs < 0 ? long.MaxValue : Environment.TickCount64 + timeoutMs, token, controlDestination);
            // A late callback only wakes the owner; it never carries a reusable URB address.
            item.Registration = token.UnsafeRegister(static state => ((UsbfsUrbQueue)state!).Signal(), this);
            queued.Enqueue(item);
            port.Wake();
            return item.Completion.Task;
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
                    throw new UsbfsException("usbfs disconnect", 19);
                }
                bool backlog = SubmitQueued(out bool closing);
                int wait = DiscardStopped(closing);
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
            port.Dispose();
            stopped.SetResult();
        }
    }

    private bool SubmitQueued(out bool closing)
    {
        closing = false;
        for (int i = 0; i < Budget; i++)
        {
            Request? item;
            lock (gate)
            {
                closing = stopping;
                if (!queued.TryDequeue(out item)) return false;
            }
            var reason = item.Stop(closing);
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

    private int DiscardStopped(bool closing)
    {
        long nearest = long.MaxValue;
        foreach (var item in pending.Values)
        {
            if (item.Discarded != StopReason.None) continue;
            var reason = item.Stop(closing);
            if (reason == StopReason.None) { nearest = Math.Min(nearest, item.Deadline); continue; }
            item.Discarded = reason;
            try { port.Discard(item.Address); }
            catch (UsbfsException ex) when (ex.Errno is 19 or 22) { } // disconnected or already completed; still reap
        }
        return nearest == long.MaxValue ? -1 : (int)Math.Clamp(nearest - Environment.TickCount64, 0, int.MaxValue);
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

    private sealed unsafe class Request(byte type, byte endpoint, byte[] data, int payloadLength, long deadline, CancellationToken token, byte[]? controlDestination)
    {
        internal readonly TaskCompletionSource<int> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly long Deadline = deadline;
        internal CancellationTokenRegistration Registration;
        internal StopReason Discarded;
        internal nint Address;
        private MemoryHandle pin;

        internal StopReason Stop(bool closing) => token.IsCancellationRequested ? StopReason.Cancel : closing ? StopReason.Close :
            Environment.TickCount64 >= Deadline ? StopReason.Timeout : StopReason.None;

        internal void Prepare()
        {
            pin = data.AsMemory().Pin();
            var urb = (UsbfsUrb*)NativeMemory.AllocZeroed((nuint)sizeof(UsbfsUrb));
            Address = (nint)urb;
            urb->Type = type;
            urb->Endpoint = endpoint;
            urb->Buffer = (nint)pin.Pointer;
            urb->BufferLength = data.Length;
        }

        private void Free()
        {
            Registration.Unregister();
            NativeMemory.Free((void*)Address);
            pin.Dispose();
        }

        internal void Fail(Exception error) { Free(); Completion.SetException(error); }

        internal void FailFor(StopReason reason, int bytesTransferred = 0)
        {
            Free();
            if (bytesTransferred == 0 && reason == StopReason.Cancel) { Completion.SetCanceled(token); return; }
            Exception error = reason switch
            {
                StopReason.Cancel => new OperationCanceledException("usbfs URB canceled.", token),
                StopReason.Timeout => new TimeoutException("usbfs URB deadline elapsed."),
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
            if (controlDestination is not null) data.AsSpan(8, count).CopyTo(controlDestination);
        }

        internal void Finish()
        {
            // Only read these fields after the REAP returned this exact pointer.
            var urb = (UsbfsUrb*)Address;
            int status = urb->Status, count = urb->ActualLength;
            if ((uint)count > (uint)payloadLength || status > 0)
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
                FailFor(Discarded, count);
            }
            else
            {
                CopyControl(count);
                Fail(new UsbfsException("usbfs URB completion", status == int.MinValue ? 5 : -status) { BytesTransferred = count });
            }
        }
    }
}
