using System.Buffers.Binary;
using Microsoft.Win32.SafeHandles;
using UsbSharp.Descriptors;

namespace UsbSharp.Linux;

internal sealed partial class UsbfsSession : IDisposable, IAsyncDisposable
{
    internal delegate int ReadControl(SafeFileHandle fd, byte request, ushort value, Span<byte> buffer);
    internal delegate void InterfaceIo(SafeFileHandle fd, bool claim, byte number);
    private readonly ReadControl read;
    private readonly InterfaceIo interfaceIo;
    private readonly object gate = new();
    private readonly SafeFileHandle fd;
    private readonly HashSet<byte> claimed = [];
    private readonly Dictionary<byte, UsbClaimedInterface> views = [];
    internal UsbDeviceDescriptor Descriptor { get; }
    internal object Identity { get; } = new();
    internal bool IsDisposed => Volatile.Read(ref disposing) || fd.IsClosed;

    private UsbfsSession(SafeFileHandle fd, UsbDeviceDescriptor descriptor, ReadControl read, InterfaceIo interfaceIo)
        => (this.fd, Descriptor, this.read, this.interfaceIo) = (fd, descriptor, read, interfaceIo);

    internal static UsbfsSession Open(UsbfsDeviceInfo snapshot)
        => OpenOwned(snapshot, UsbfsNative.Open(snapshot.Node), static (fd, request, value, buffer) => UsbfsNative.ReadControl(fd, request, value, buffer), UsbfsNative.Interface);

    // Takes ownership even when the descriptor does not match the enumeration snapshot.
    internal static UsbfsSession OpenOwned(UsbfsDeviceInfo snapshot, SafeFileHandle fd, ReadControl read, InterfaceIo interfaceIo)
    {
        try
        {
            Span<byte> raw = stackalloc byte[18];
            ReadExactly(read, fd, 6, 0x0100, raw);
            var descriptor = UsbDeviceDescriptor.Parse(raw);
            if (descriptor.VendorId != snapshot.Vendor || descriptor.ProductId != snapshot.Product)
                throw new IOException("USB address now belongs to a different device.");
            return new(fd, descriptor, read, interfaceIo);
        }
        catch { fd.Dispose(); throw; }
    }

    private static void ReadExactly(ReadControl read, SafeFileHandle fd, byte request, ushort value, Span<byte> destination)
    {
        if (read(fd, request, value, destination) != destination.Length)
            throw new InvalidDataException("Short USB descriptor or configuration reply.");
    }

    internal UsbConfigurationDescriptor? ActiveConfiguration()
    {
        lock (gate)
        {
            EnsureSetup();
            Span<byte> active = stackalloc byte[1];
            ReadExactly(read, fd, 8, 0, active);
            if (active[0] == 0) return null;
            Span<byte> header = stackalloc byte[9];
            for (int index = 0; index < Descriptor.ConfigurationCount; index++)
            {
                ushort value = (ushort)(0x0200 | index);
                ReadExactly(read, fd, 6, value, header);
                int length = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
                if (header[0] != 9 || header[1] != 2 || length < 9) throw new InvalidDataException("Invalid configuration header.");
                if (header[5] != active[0]) continue;
                byte[] raw = new byte[length];
                ReadExactly(read, fd, 6, value, raw);
                if (!header.SequenceEqual(raw.AsSpan(0, 9))) throw new InvalidDataException("Configuration header changed.");
                return UsbConfigurationDescriptor.Parse(raw);
            }
            throw new InvalidDataException("Active configuration value not present in device descriptors.");
        }
    }

    internal UsbClaimedInterface ClaimView(byte number)
    {
        // Do not let the first async transfer freeze setup between CLAIM and
        // endpoint discovery (including rollback on a short descriptor read).
        lock (gate)
        {
            CheckOpen();
            if (views.TryGetValue(number, out var view)) return view;
            Claim(number);
            try
            {
                LoadEndpoints(number);
                return views[number] = new(this, number);
            }
            catch
            {
                Release(number);
                throw;
            }
        }
    }

    internal void Claim(byte number)
    {
        lock (gate)
        {
            EnsureSetup();
            if (claimed.Contains(number)) throw new InvalidOperationException("Interface already claimed in this session.");
            interfaceIo(fd, true, number);
            claimed.Add(number);
        }
    }

    internal void Release(byte number)
    {
        lock (gate)
        {
            EnsureSetup();
            if (!claimed.Contains(number)) throw new InvalidOperationException("Interface not claimed in this session.");
            interfaceIo(fd, false, number);
            claimed.Remove(number);
            views.Remove(number);
            activeEndpoints.Remove(number);
            configurations.Remove(number);
        }
    }

    // The owner thread roots the queue, not the session. Stop it if its caller forgot disposal.
    ~UsbfsSession()
    {
        try { asyncQueue?.Stop(); }
        catch { /* Finalizer: the owner will observe a broken eventfd. */ }
    }

    public void Dispose()
    {
        if (InUnpin) throw new InvalidOperationException("Use DisposeAsync without blocking inside Unpin.");
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private Task? closeTask;

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (asyncQueue?.IsInlineOwner == true && !fd.IsClosed)
                throw new InvalidOperationException("Exit the inline consumer before disposal on its owner thread.");
            if (closeTask is not null) return new(closeTask);
            disposing = true;
            if (asyncQueue is { } queue)
            {
                Task stopped = queue.Stop();
                if (custom is { Count: > 0 }) stopped = Task.WhenAll(stopped, CustomDrain(null));
                closeTask = changeTask is { IsCompleted: false } active
                    ? FinishClose(stopped, active) : stopped;
            }
            else
            {
                fd.Dispose(); // also releases claims
                closeTask = Task.CompletedTask;
            }
            GC.SuppressFinalize(this);
            return new(closeTask);
        }
    }

    private static async Task FinishClose(Task stopped, Task active)
    {
        await stopped.ConfigureAwait(false);
        // The original switch task reports its own error. Close waits for its cleanup.
        await active.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
