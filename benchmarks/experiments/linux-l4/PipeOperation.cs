using UsbSharp;
#if FIXED_STUDY
using UsbSharp.Linux;
#endif

// Both arms run the same IO loop. Async modes can await the original Task.
// The receipt arm only takes terminal results on the dedicated consumer.
internal readonly struct PipeOperation
{
    private readonly Task<int>? task;
    internal PipeOperation(Task<int> task) => this.task = task;
    internal Task<int> Task => task ?? throw new InvalidOperationException("Receipt has no Task");
#if FIXED_STUDY
    private readonly UsbfsReceipt receipt;
    internal PipeOperation(UsbfsReceipt receipt) => this.receipt = receipt;
    internal bool IsCompleted => task?.IsCompleted ?? receipt.IsCompleted;
    internal int Take() => task is null ? receipt.GetResult() : task.GetAwaiter().GetResult();
#else
    internal bool IsCompleted => Task.IsCompleted;
    internal int Take() => Task.GetAwaiter().GetResult();
#endif
}

internal sealed class PipeSlot(UsbDevice device)
{
#if FIXED_STUDY
    private readonly UsbfsResultSlot? slot = AppContext.GetData("LinuxPerf.Consumer") as string == "R"
        ? new UsbfsResultSlot() : null;
#endif

    internal PipeOperation Read(UsbEndpoint endpoint, Memory<byte> data, CancellationToken token)
    {
#if FIXED_STUDY
        if (slot is not null) return new(device.ReadReceipt(slot, endpoint, data, token));
#endif
        return new(device.ReadAsync(endpoint, data, token));
    }

    internal PipeOperation Write(UsbEndpoint endpoint, ReadOnlyMemory<byte> data, CancellationToken token)
    {
#if FIXED_STUDY
        if (slot is not null) return new(device.WriteReceipt(slot, endpoint, data, token));
#endif
        return new(device.WriteAsync(endpoint, data, token));
    }
}
