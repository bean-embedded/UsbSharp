using System.Buffers.Binary;
using UsbSharp.Descriptors;

namespace UsbSharp.Linux;

internal sealed partial class UsbfsSession
{
    private UsbfsUrbQueue? asyncQueue;
    private sealed record EndpointSnapshot(ReadOnlyMemory<byte> Configuration, byte Setting,
        IReadOnlyList<UsbEndpointDescriptor> Endpoints);
    private readonly Dictionary<byte, EndpointSnapshot> activeEndpoints = [];
    private readonly Dictionary<byte, ReadOnlyMemory<byte>> configurations = [];
    private byte? changing;
    private Task? changeTask;
    private bool disposing;

    private void CheckOpen() => ObjectDisposedException.ThrowIf(disposing || fd.IsClosed, this);

    private void CheckAdmission(byte number)
    {
        CheckOpen();
        if (changing == number) throw new InvalidOperationException("Interface setting change in progress.");
    }

    private void EnsureSetup()
    {
        CheckOpen();
        if (asyncQueue is not null) throw new InvalidOperationException("Interface setup must finish before async I/O starts.");
    }

    internal IReadOnlyList<UsbEndpointDescriptor> LoadEndpoints(byte number) => LoadEndpoints(number, out _);

    internal IReadOnlyList<UsbEndpointDescriptor> LoadEndpoints(byte number, out byte alternate)
    {
        lock (gate)
        {
            CheckAdmission(number);
            if (!claimed.Contains(number)) throw new InvalidOperationException("Claim the interface before loading its endpoints.");
            if (asyncQueue is not null)
            {
                if (!activeEndpoints.TryGetValue(number, out var current))
                    throw new InvalidOperationException("No confirmed endpoints. Select a setting or reopen the session.");
                alternate = current.Setting;
                return current.Endpoints;
            }
            // A failed revalidation must not leave the previous endpoint set eligible for submission.
            activeEndpoints.Remove(number, out var previous);
            configurations.Remove(number);
            var configuration = ActiveConfiguration() ?? throw new InvalidDataException("Device is not configured.");
            var group = configuration.Interfaces.SingleOrDefault(x => x.InterfaceNumber == number)
                ?? throw new InvalidDataException("The claimed interface is not in the active configuration.");
            byte setting = alternate = ReadSetting(number, group);
            // Endpoints are admitted by reference identity. Independent IN and OUT lookups
            // in the same claim must preserve identity even though parsing creates new records.
            if (previous is null || previous.Setting != setting ||
                !previous.Configuration.Span.SequenceEqual(configuration.Raw.Span))
            {
                var active = group.AlternateSettings.SingleOrDefault(x => x.AlternateSetting == setting)
                    ?? throw new InvalidDataException("GET_INTERFACE returned an undeclared alternate setting.");
                previous = new EndpointSnapshot(configuration.Raw, setting, active.Endpoints);
            }
            configurations[number] = configuration.Raw;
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
            configurations.Remove(number);
            UsbfsNative.SetInterface(fd, number, setting);
        }
    }

    private byte ReadSetting(byte number, UsbInterfaceGroup group)
    {
        if (group.AlternateSettings is [var only]) return only.AlternateSetting;
        Span<byte> reply = stackalloc byte[1];
        if (UsbfsNative.ReadControl(fd, 10, 0, reply, 0x81, number) != 1)
            throw new InvalidDataException("Short GET_INTERFACE reply.");
        return reply[0];
    }

    // Select by bAlternateSetting value. After the first I/O only the URB owner may use the fd.
    // On failure the descriptor for validation is retained, but the old endpoints stay invalid.
    internal Task SetAlternateAsync(byte number, byte setting)
    {
        lock (gate)
        {
            CheckOpen();
            if (changing.HasValue) throw new InvalidOperationException("Another setting change is in progress.");
            if (!claimed.Contains(number)) throw new InvalidOperationException("Claim the interface before selecting a setting.");
            if (asyncQueue is null && !configurations.ContainsKey(number)) LoadEndpoints(number);
            if (!configurations.TryGetValue(number, out var raw))
                throw new InvalidOperationException("Load the interface endpoints before starting I/O.");
            // Reparse to get distinct endpoint identities even when returning to an earlier setting.
            var config = UsbConfigurationDescriptor.Parse(raw.Span);
            var group = config.Interfaces.Single(x => x.InterfaceNumber == number);
            var target = group.AlternateSettings.SingleOrDefault(x => x.AlternateSetting == setting)
                ?? throw new ArgumentOutOfRangeException(nameof(setting));
            var queue = Queue();
            changing = number;
            activeEndpoints.Remove(number);
            return changeTask = ApplyAlternateAsync(queue, group, target, config.Raw);
        }
    }

    private async Task ApplyAlternateAsync(UsbfsUrbQueue queue, UsbInterfaceGroup group, UsbAlternateDescriptor target,
        ReadOnlyMemory<byte> raw)
    {
        byte number = group.InterfaceNumber;
        try
        {
            await queue.ChangeInterface(number, () =>
            {
                UsbfsNative.SetInterface(fd, number, target.AlternateSetting);
                if (ReadSetting(number, group) != target.AlternateSetting)
                    throw new InvalidDataException("GET_INTERFACE did not confirm the requested alternate setting.");
            }).ConfigureAwait(false);
            lock (gate)
            {
                CheckOpen();
                activeEndpoints[number] = new(raw, target.AlternateSetting, target.Endpoints);
            }
        }
        finally
        {
            lock (gate) changing = null;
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
            CheckAdmission(number);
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
            if (buffer.Length == 0 && (endpoint.Address & 0x80) != 0) return Task.FromResult(0);
            return Queue().Submit(type, endpoint.Address, buffer, buffer.Length, timeoutMs, token, interfaceNumber: number);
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
            CheckOpen();
            byte? owner = null;
            if (recipient == 1)
            {
                owner = (byte)index;
                CheckAdmission(owner.Value);
                if (!claimed.Contains(owner.Value))
                    throw new InvalidOperationException("Control recipient is not a claimed interface.");
            }
            else if (recipient == 2 && ((byte)index & 0x0f) != 0)
            {
                foreach (var (number, snapshot) in activeEndpoints)
                    if (snapshot.Endpoints.Any(x => x.Address == (byte)index)) { owner = number; break; }
                if (!owner.HasValue) throw new InvalidOperationException("Control endpoint is not active.");
                CheckAdmission(owner.Value);
            }
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            var transfer = new byte[8 + buffer.Length];
            transfer[0] = requestType; transfer[1] = request;
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(2), value);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(4), index);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(6), (ushort)buffer.Length);
            bool isIn = (requestType & 0x80) != 0;
            if (!isIn) buffer.CopyTo(transfer, 8);
            return Queue().Submit(UsbfsUrbPort.ControlType, 0, transfer, buffer.Length, timeoutMs, token, isIn ? buffer : null, owner);
        }
    }
}
