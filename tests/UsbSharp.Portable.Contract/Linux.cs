// Review adapter. Slices use staging until the backend has a Memory<T> ownership contract.
using System.Runtime.InteropServices;
using UsbSharp.Descriptors;
using UsbSharp.Linux;

namespace UsbSharp;

public enum UsbTransferType { Control, Isochronous, Bulk, Interrupt }
public enum UsbRequestType : byte { Standard, Class, Vendor }
public enum UsbRequestRecipient : byte { Device, Interface, Endpoint, Other }

public sealed class UsbEndpoint
{
    internal UsbEndpoint(byte number, byte setting, UsbEndpointDescriptor descriptor)
        => (InterfaceNumber, AlternateSetting, Descriptor) = (number, setting, descriptor);

    internal UsbEndpointDescriptor Descriptor { get; }
    public byte InterfaceNumber { get; }
    public byte AlternateSetting { get; }
    public byte PipeId => Descriptor.Address;
    public byte Number => (byte)(PipeId & 0x0f);
    public bool IsIn => (PipeId & 0x80) != 0;
    public bool IsOut => !IsIn;
    public UsbTransferType TransferType => (UsbTransferType)(Descriptor.Attributes & 3);
    public ushort MaximumPacketSize => Descriptor.MaxPacketSize;
    public byte Interval => Descriptor.Interval;
}

public sealed class UsbClaimedInterface
{
    private readonly UsbfsSession session;
    internal UsbClaimedInterface(UsbfsSession session, byte number) => (this.session, InterfaceNumber) = (session, number);
    public byte InterfaceNumber { get; }

    public IReadOnlyList<UsbEndpoint> QueryActiveEndpoints()
    {
        var endpoints = session.LoadEndpoints(InterfaceNumber, out byte setting);
        return Array.AsReadOnly(endpoints.Select(e => new UsbEndpoint(InterfaceNumber, setting, e)).ToArray());
    }

    public Task SetAlternateSettingAsync(byte settingNumber) => session.SetAlternateAsync(InterfaceNumber, settingNumber);
}

public sealed class UsbDevice : IDisposable, IAsyncDisposable
{
    private readonly UsbfsSession session;
    private readonly Dictionary<byte, UsbClaimedInterface> claims = [];
    private UsbDevice(UsbfsSession session) => this.session = session;
    internal static UsbDevice OpenMatch(UsbfsDeviceInfo match) => new(UsbfsSession.Open(match));
    public UsbDeviceDescriptor ReadDeviceDescriptor() => session.Descriptor;
    public UsbConfigurationDescriptor? ReadActiveConfiguration() => session.ActiveConfiguration();

    public UsbClaimedInterface ClaimInterface(byte interfaceNumber)
    {
        lock (claims)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (claims.TryGetValue(interfaceNumber, out var existing)) return existing;
            session.Claim(interfaceNumber);
            try
            {
                session.LoadEndpoints(interfaceNumber);
                return claims[interfaceNumber] = new UsbClaimedInterface(session, interfaceNumber);
            }
            catch { session.Release(interfaceNumber); throw; }
        }
    }

    public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer) => ReadAsync(endpoint, buffer, default);
    public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<int>(cancellationToken);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsIn) throw new ArgumentException("Read requires IN.", nameof(endpoint));
        if (buffer.IsEmpty) return session.TransferAsync(endpoint.InterfaceNumber, endpoint.Descriptor, [], token: cancellationToken);
        if (WholeArray(buffer) is { } array)
            return session.TransferAsync(endpoint.InterfaceNumber, endpoint.Descriptor, array, token: cancellationToken);
        byte[] staging = new byte[buffer.Length];
        var read = session.TransferAsync(endpoint.InterfaceNumber, endpoint.Descriptor, staging, token: cancellationToken);
        return CopyRead(read, staging, buffer);
    }

    public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer) => WriteAsync(endpoint, buffer, default);
    public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<int>(cancellationToken);
        ArgumentNullException.ThrowIfNull(endpoint);
        if (!endpoint.IsOut) throw new ArgumentException("Write requires OUT.", nameof(endpoint));
        return session.TransferAsync(endpoint.InterfaceNumber, endpoint.Descriptor,
            WholeArray(buffer) ?? buffer.ToArray(), token: cancellationToken);
    }

    private static byte[]? WholeArray(ReadOnlyMemory<byte> buffer) =>
        MemoryMarshal.TryGetArray(buffer, out var a) && a.Array?.Length == buffer.Length ? a.Array : null;

    private static async Task<int> CopyRead(Task<int> read, byte[] staging, Memory<byte> buffer)
    {
        int count = await read.ConfigureAwait(false);
        staging.AsSpan(0, count).CopyTo(buffer.Span);
        return count;
    }

    public Task<int> ControlReadAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request,
        ushort value, ushort index, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<int>(cancellationToken);
        byte kind = RequestType(type, recipient, true, buffer.Length);
        byte[] staging = new byte[buffer.Length];
        var task = session.ControlAsync(kind,
            request, value, index, staging, token: cancellationToken);
        return CopyRead(task, staging, buffer);
    }

    public Task<int> ControlWriteAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request,
        ushort value, ushort index, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromCanceled<int>(cancellationToken);
        return session.ControlAsync(RequestType(type, recipient, false, buffer.Length), request,
            value, index, buffer.ToArray(), token: cancellationToken);
    }

    private static byte RequestType(UsbRequestType type, UsbRequestRecipient recipient, bool input, int length)
    {
        if (type > UsbRequestType.Vendor || recipient > UsbRequestRecipient.Other || length > 4096)
            throw new ArgumentException("Invalid portable control request.");
        return (byte)((input ? 0x80 : 0) | ((int)type << 5) | (int)recipient);
    }

    private bool disposed;
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync()
    {
        lock (claims) { disposed = true; return session.DisposeAsync(); }
    }
}

internal static class ProbeChecks
{
    internal static void RequireVirtualController(Discovery.UsbDeviceMatch match)
    {
        var snapshot = UsbfsDeviceInfo.Find(match.VendorId, match.ProductId).Single();
        var path = Directory.ResolveLinkTarget($"/sys/bus/usb/devices/{snapshot.Topology}", true)?.FullName;
        if (snapshot.Node != match.DevicePath || path?.Contains("/dummy_hcd.0/", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Gadget mode requires the isolated Linux test VM.");
    }

    internal static void VerifyDescriptor(UsbDevice device, UsbDeviceDescriptor descriptor, byte[] control)
    {
        if (UsbDeviceDescriptor.Parse(control) != descriptor)
            throw new InvalidDataException("Unexpected control read.");
    }
}
