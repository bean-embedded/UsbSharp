using System.Buffers.Binary;
using UsbSharp.Descriptors;

namespace UsbSharp.Linux;

internal sealed partial class UsbfsSession
{
    private UsbfsUrbQueue? asyncQueue;
    private sealed record EndpointSnapshot(ReadOnlyMemory<byte> Configuration, byte Setting,
        IReadOnlyList<UsbEndpointDescriptor> Endpoints);
    private readonly Dictionary<byte, EndpointSnapshot> activeEndpoints = [];

    private void EnsureSetup()
    {
        ObjectDisposedException.ThrowIf(fd.IsClosed, this);
        if (asyncQueue is not null) throw new InvalidOperationException("Interface setup must finish before async I/O starts.");
    }

    internal IReadOnlyList<UsbEndpointDescriptor> LoadEndpoints(byte number)
    {
        lock (gate)
        {
            EnsureSetup();
            if (!claimed.Contains(number)) throw new InvalidOperationException("Claim the interface before loading its endpoints.");
            // A failed revalidation must not leave the previous endpoint set eligible for submission.
            activeEndpoints.Remove(number, out var previous);
            var configuration = ActiveConfiguration() ?? throw new InvalidDataException("Device is not configured.");
            var group = configuration.Interfaces.SingleOrDefault(x => x.InterfaceNumber == number)
                ?? throw new InvalidDataException("The claimed interface is not in the active configuration.");
            byte setting;
            if (group.AlternateSettings is [var only]) setting = only.AlternateSetting;
            else
            {
                Span<byte> reply = stackalloc byte[1];
                if (UsbfsNative.ReadControl(fd, 10, 0, reply, 0x81, number) != 1)
                    throw new InvalidDataException("Short GET_INTERFACE reply.");
                setting = reply[0];
            }
            // Endpoints are admitted by reference identity. Independent IN and OUT lookups
            // in the same claim must preserve identity even though parsing creates new records.
            if (previous is null || previous.Setting != setting ||
                !previous.Configuration.Span.SequenceEqual(configuration.Raw.Span))
            {
                var active = group.AlternateSettings.SingleOrDefault(x => x.AlternateSetting == setting)
                    ?? throw new InvalidDataException("GET_INTERFACE returned an undeclared alternate setting.");
                previous = new EndpointSnapshot(configuration.Raw, setting, active.Endpoints);
            }
            activeEndpoints[number] = previous;
            return previous.Endpoints;
        }
    }

    internal void SetAlternate(byte number, byte setting)
    {
        lock (gate)
        {
            EnsureSetup();
            if (!claimed.Contains(number)) throw new InvalidOperationException("Claim the interface before changing its alternate setting.");
            var group = ActiveConfiguration()?.Interfaces.SingleOrDefault(x => x.InterfaceNumber == number);
            if (group?.AlternateSettings.Any(x => x.AlternateSetting == setting) != true)
                throw new ArgumentOutOfRangeException(nameof(setting));
            activeEndpoints.Remove(number); // require a fresh snapshot even if ioctl fails
            UsbfsNative.SetInterface(fd, number, setting);
        }
    }

    private UsbfsUrbQueue Queue() => asyncQueue ??= new(new UsbfsUrbPort(fd));

    // L2 internal array APIs: pin exactly the supplied array for Bulk/Interrupt; stage control setup + payload.
    // Buffers belong to the request until the original Task ends, not a caller's WaitAsync timeout.
    internal Task<int> TransferAsync(byte number, UsbEndpointDescriptor endpoint, byte[] buffer, int timeoutMs = -1,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(buffer);
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(fd.IsClosed, this);
            if (!claimed.Contains(number) || !activeEndpoints.TryGetValue(number, out var snapshot) ||
                !snapshot.Endpoints.Any(x => ReferenceEquals(x, endpoint)))
                throw new ArgumentException("Use an active endpoint from the claimed interface in this session.", nameof(endpoint));
            byte type = (endpoint.Attributes & 3) switch
            {
                2 => UsbfsUrbPort.BulkType,
                3 => UsbfsUrbPort.InterruptType,
                _ => throw new NotSupportedException("Only Bulk and Interrupt transfers are supported here.")
            };
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            return Queue().Submit(type, endpoint.Address, buffer, buffer.Length, timeoutMs, token);
        }
    }

    internal Task<int> ControlAsync(byte requestType, byte request, ushort value, ushort index, byte[] buffer,
        int timeoutMs = -1, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (buffer.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        // Exclude standard operations that bypass this session's configuration/claim model.
        int recipient = requestType & 0x1f;
        if ((requestType & 0x60) == 0 && (request is 5 or 9 or 11))
            throw new NotSupportedException("Changing address, configuration or alternate setting through the async control path is not supported.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(fd.IsClosed, this);
            if ((recipient == 1 && !claimed.Contains((byte)index)) || (recipient == 2 && ((byte)index & 0x0f) != 0 &&
                !activeEndpoints.Values.Any(snapshot => snapshot.Endpoints.Any(x => x.Address == (byte)index))))
                throw new InvalidOperationException("Control recipient is not in a claimed interface.");
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            var transfer = new byte[8 + buffer.Length];
            transfer[0] = requestType; transfer[1] = request;
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(2), value);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(4), index);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(6), (ushort)buffer.Length);
            bool isIn = (requestType & 0x80) != 0;
            if (!isIn) buffer.CopyTo(transfer, 8);
            return Queue().Submit(UsbfsUrbPort.ControlType, 0, transfer, buffer.Length, timeoutMs, token, isIn ? buffer : null);
        }
    }
}
