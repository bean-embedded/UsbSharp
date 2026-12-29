namespace UsbSharp.Linux;

// One caller-owned slot per concurrent pipe operation. A receipt is a single-use
// result, not ownership of the reusable native request. No session or buffer is
// retained here; even an unconsumed result cannot keep the URB pinned.
internal sealed class UsbfsResultSlot
{
    private readonly object gate = new();
    private long issued;
    private long completed;
    private bool occupied;
    private int count;
    private Exception? error;
    private CancellationToken canceled;

    internal UsbfsReceipt Reserve()
    {
        lock (gate)
        {
            if (occupied) throw new InvalidOperationException("Consume the previous receipt before submitting again.");
            issued = checked(issued + 1);
            occupied = true;
            return new(this, issued);
        }
    }

    internal bool IsReady(long generation)
    {
        long observed = Volatile.Read(ref completed);
        if (observed == generation) return true;
        if (observed == -generation || Volatile.Read(ref issued) != generation)
            throw new InvalidOperationException("Stale receipt.");
        return false;
    }

    internal void Publish(long generation, int bytes, Exception? failure, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            if (!occupied || generation != issued || completed == generation)
                throw new InvalidOperationException("Invalid or duplicate completion.");
            count = bytes;
            error = failure;
            canceled = cancellation;
            Volatile.Write(ref completed, generation);
        }
    }

    internal int Take(long generation)
    {
        int bytes;
        Exception? failure;
        CancellationToken cancellation;
        lock (gate)
        {
            if (!occupied || generation != issued || completed != generation)
                throw new InvalidOperationException("Receipt is stale or still pending.");
            bytes = count;
            failure = error;
            cancellation = canceled;
            canceled = default;
            error = null;
            occupied = false;
            Volatile.Write(ref completed, -generation);
        }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        cancellation.ThrowIfCancellationRequested();
        return bytes;
    }
}

internal readonly struct UsbfsReceipt(UsbfsResultSlot slot, long generation)
{
    internal bool IsCompleted => slot.IsReady(generation);
    internal int GetResult() => slot.Take(generation);
    internal void Publish(int count, Exception? error = null) => slot.Publish(generation, count, error);
    internal void Cancel(CancellationToken token) => slot.Publish(generation, 0, null, token);
}
