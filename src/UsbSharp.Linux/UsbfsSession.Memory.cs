using System.Buffers;
using System.Runtime.InteropServices;
using UsbSharp.Descriptors;

namespace UsbSharp.Linux;

internal sealed partial class UsbfsSession
{
    // Only user-managed memory needs a separate retirement phase. Native completion
    // must never run a user's Unpin on the sole thread that reaps device URBs.
    private Dictionary<Task<int>, byte?>? custom;
    [ThreadStatic] private static Stack<UsbfsSession>? unpinStack;
    private bool InUnpin => unpinStack?.Contains(this) == true;

    private static bool IsCustom(ReadOnlyMemory<byte> buffer)
        => MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(buffer, out _);

    private static unsafe nint AddressOf(MemoryHandle pin) =>
        pin.Pointer == null ? throw new InvalidOperationException("Pin returned a null address.") : (nint)pin.Pointer;

    private static unsafe Span<byte> PinnedBytes(nint address, int count) => new((void*)address, count);

    private void Unpin(MemoryHandle pin)
    {
        var stack = unpinStack ??= new();
        stack.Push(this);
        try { pin.Dispose(); }
        finally { stack.Pop(); }
    }

    // Called under gate. Observing failure is the original caller's responsibility.
    private Task CustomDrain(byte? number)
    {
        if (custom is null || custom.Count == 0) return Task.CompletedTask;
        var tasks = custom.Where(entry => !number.HasValue || entry.Value == number).Select(entry => entry.Key);
        return WaitForRetirement(Task.WhenAll(tasks));
    }

    private static async Task WaitForRetirement(Task all) =>
        await all.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    private Task<int> SubmitCustom(byte number, UsbEndpointDescriptor endpoint, ReadOnlyMemory<byte> buffer,
        int timeoutMs, CancellationToken token)
        => WithPin(buffer, token, address =>
        {
            // Pin may have closed the device or changed the setting. Recheck under gate.
            byte type = ValidatePipe(number, endpoint);
            var task = Queue().SubmitMemory(type, endpoint.Address, buffer, buffer.Length, timeoutMs, token,
                interfaceNumber: number, pinnedAddress: address);
            return (task, number, null);
        });

    private Task<int> SubmitCustomControl(byte requestType, byte request, ushort value, ushort index,
        ReadOnlyMemory<byte> buffer, int timeoutMs, CancellationToken token)
    {
        object? expected;
        lock (gate)
        {
            CheckOpen();
            expected = ControlSnapshot(requestType, index);
        }
        return WithPin(buffer, token, address =>
        {
            if (!ReferenceEquals(expected, ControlSnapshot(requestType, index)))
                throw new InvalidOperationException("The target changed during control-buffer Pin.");
            bool input = (requestType & 0x80) != 0;
            byte[] data = new byte[buffer.Length];
            if (!input) PinnedBytes(address, data.Length).CopyTo(data);
            var task = SubmitControl(requestType, request, value, index, data, timeoutMs, token, out var owner);
            return (task, owner, input ? data : null);
        });
    }

    private Task<int> WithPin(ReadOnlyMemory<byte> buffer, CancellationToken token,
        Func<nint, (Task<int> Task, byte? Interface, byte[]? Result)> submit)
    {
        var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        MemoryHandle pin;
        try { pin = buffer.Pin(); }
        catch (Exception error) { return Task.FromException<int>(error); }
        try
        {
            nint address = AddressOf(pin);
            (Task<int> Task, byte? Interface, byte[]? Result) op;
            lock (gate)
            {
                CheckOpen();
                token.ThrowIfCancellationRequested();
                custom ??= [];
                custom.EnsureCapacity(custom.Count + 1);
                op = submit(address);
                custom.Add(completion.Task, op.Interface);
            }
            _ = RetireCustom(op.Task, pin, address, op.Result, completion);
        }
        catch (Exception error)
        {
            try { Unpin(pin); }
            catch (Exception cleanup) { return Task.FromException<int>(cleanup); }
            if (error is OperationCanceledException && token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            return Task.FromException<int>(error);
        }
        return completion.Task;
    }

    private async Task RetireCustom(Task<int> transfer, MemoryHandle pin, nint address, byte[]? controlRead,
        TaskCompletionSource<int> completion)
    {
        await ((Task)transfer).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            try
            {
                if (controlRead is not null)
                {
                    int count;
                    try { count = transfer.GetAwaiter().GetResult(); }
                    catch (UsbException ex) { count = ex.BytesTransferred ?? 0; }
                    catch (Exception ex) { count = ex.Data["BytesTransferred"] is int n ? n : 0; }
                    if ((uint)count <= (uint)controlRead.Length)
                        controlRead.AsSpan(0, count).CopyTo(PinnedBytes(address, count));
                }
            }
            finally { Unpin(pin); }
            completion.SetFromTask(transfer);
        }
        catch (Exception error) { completion.TrySetException(error); }
        finally
        {
            // The queue's own Task can complete before custom memory is unpinned.
            // Wake again only after the caller's actual Task is terminal.
            completionSignal?.Notify();
            lock (gate) custom!.Remove(completion.Task);
        }
    }
}
