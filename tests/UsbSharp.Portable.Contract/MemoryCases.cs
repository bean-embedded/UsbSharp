using System.Buffers;
using System.Runtime.InteropServices;
using UsbSharp;

// Array-backed MemoryManager that deliberately exercises the custom-pin path.
internal sealed class ProbeBuffer(int length) : MemoryManager<byte>
{
    private readonly byte[] data = Enumerable.Repeat((byte)0xcc, length + 2).ToArray();
    private GCHandle handle;
    private int pins, unpins;
    internal Action? OnPin, OnUnpin;
    internal bool Idle => !handle.IsAllocated && pins == unpins;
    internal int Pins => pins;
    internal Memory<byte> Slice => Memory.Slice(1, length);
    public override Span<byte> GetSpan() => data;

    public override unsafe MemoryHandle Pin(int elementIndex = 0)
    {
        if (elementIndex != 1 || handle.IsAllocated) throw new InvalidDataException("Expected exactly one offset pin");
        OnPin?.Invoke();
        handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        pins++;
        return new MemoryHandle((byte*)handle.AddrOfPinnedObject() + elementIndex, default, this);
    }

    public override void Unpin()
    {
        try { OnUnpin?.Invoke(); }
        finally { handle.Free(); unpins++; }
    }

    internal void Check(int expected)
    {
        if (!Idle || pins != expected || data[0] != 0xcc || data[^1] != 0xcc)
            throw new InvalidDataException($"Invalid pin lifetime or guard bytes: pins={pins}, unpins={unpins}");
    }

    protected override void Dispose(bool disposing) => Check(pins);
}

internal static class MemoryCases
{
    internal static async Task Run(UsbDevice device, UsbEndpoint input, UsbEndpoint output, CancellationToken token)
    {
        using var receive = new ProbeBuffer(512);
        using var send = new ProbeBuffer(7);
        using var control = new ProbeBuffer(18);
        var query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
        query.CopyTo(send.Slice);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Canceled(device.ReadAsync(input, receive.Slice, canceled.Token), canceled.Token);
        receive.Check(0);

        using var cancelPin = new CancellationTokenSource();
        receive.OnPin = cancelPin.Cancel;
        await Canceled(device.ReadAsync(input, receive.Slice, cancelPin.Token), cancelPin.Token);
        receive.OnPin = null;
        receive.Check(1);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var waiting = device.ReadAsync(input, receive.Slice, stop.Token);
        if (waiting.IsCompleted || receive.Idle) throw new Exception("Pending read was not pinned");
        stop.Cancel();
        await Canceled(waiting, stop.Token);
        receive.Check(2);

        var read = device.ReadAsync(input, receive.Slice, token);
        if (await device.WriteAsync(output, send.Slice, token) != query.Length) throw new IOException("Short custom OUT");
        int size = await read;
        receive.Check(3);
        send.Check(1);
        var reply = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, receive.Slice.Span[..size]);
        Usb2CanFdProtocol.DescribeVersion(reply, device.ReadDeviceDescriptor().ProductId);
        if (receive.Slice.Span[size..].ContainsAnyExcept((byte)0xcc)) throw new IOException("Short read overwrote tail");
        if (await device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 6, 0x0100, 0,
            control.Slice, token) != 18 || control.Slice.Span[0] != 18) throw new IOException("Custom control read");
        control.Check(1);

        // A user can initiate asynchronous disposal from Unpin, but not block on its own cleanup.
        Task? close = null;
        receive.OnUnpin = () =>
        {
            try { device.Dispose(); throw new Exception("Synchronous close during Unpin"); }
            catch (InvalidOperationException) { }
            close = device.DisposeAsync().AsTask();
            if (close.IsCompleted) throw new Exception("Dispose finished while Unpin was running");
        };
        using var last = CancellationTokenSource.CreateLinkedTokenSource(token);
        var final = device.ReadAsync(input, receive.Slice, last.Token);
        last.Cancel();
        await Canceled(final, last.Token);
        await (close ?? throw new Exception("Missing Unpin")).WaitAsync(TimeSpan.FromSeconds(4));
        receive.Check(4);
        Console.WriteLine("PASS custom memory: pre-cancel, Pin cancellation, original token, short read, OUT, control, Unpin close");
    }

    private static async Task Canceled(Task<int> task, CancellationToken token)
    {
        try { await task.WaitAsync(TimeSpan.FromSeconds(4)); throw new Exception("Expected cancellation"); }
        catch (OperationCanceledException e) when (e.CancellationToken == token && task.IsCanceled) { }
    }
}
