using System.Buffers.Binary;
using UsbSharp.Descriptors;

namespace UsbSharp.Linux;

internal sealed partial class UsbfsSession
{
    private UsbfsUrbQueue? asyncQueue;
    private sealed record EndpointSnapshot(ReadOnlyMemory<byte> Configuration, byte Number, byte Setting,
        IReadOnlyList<UsbEndpointDescriptor> Endpoints)
    {
        // A record with equal fields may belong to an earlier claim. Keep the
        // identity check without a capturing predicate on every submission.
        internal bool ContainsEndpoint(UsbEndpointDescriptor endpoint)
        {
            for (int i = 0; i < Endpoints.Count; i++)
                if (ReferenceEquals(Endpoints[i], endpoint)) return true;
            return false;
        }
    }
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
                previous = new EndpointSnapshot(configuration.Raw, number, setting, active.Endpoints);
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

    // Select by bAlternateSetting value. Only the owner applies the setting.
    // On failure the descriptor for validation is retained, but the old endpoints stay invalid.
    internal Task SetAlternateAsync(byte number, byte setting)
    {
        lock (gate)
        {
            CheckOpen();
            if (InUnpin) throw new InvalidOperationException("Cannot change settings from Unpin.");
            if (asyncQueue?.IsInlineOwner == true)
                throw new InvalidOperationException("An inline consumer cannot wait for its own interface change.");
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
            return changeTask = ApplyAlternateAsync(queue, group, target, config.Raw, CustomDrain(number));
        }
    }

    private async Task ApplyAlternateAsync(UsbfsUrbQueue queue, UsbInterfaceGroup group, UsbAlternateDescriptor target,
        ReadOnlyMemory<byte> raw, Task drain)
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
                activeEndpoints[number] = new(raw, number, target.AlternateSetting, target.Endpoints);
            }
        }
        finally
        {
            await drain.ConfigureAwait(false);
            lock (gate) changing = null;
        }
    }

    private UsbfsCompletionSignal? completionSignal;

    internal void RunInline(Action<UsbfsUrbQueue> consume)
    {
        ArgumentNullException.ThrowIfNull(consume);
        UsbfsUrbQueue queue;
        lock (gate)
        {
            EnsureSetup();
            if (completionSignal is not null)
                throw new InvalidOperationException("Inline and signaled consumers are mutually exclusive.");
            asyncQueue = queue = new(new UsbfsUrbPort(fd), inline: true);
        }
        // Never hold the session lock over the consumer or poll. Keep this
        // session rooted until the queue has finished draining the private fd.
        try { queue.RunInline(consume); }
        finally { GC.KeepAlive(this); }
    }

    internal UsbfsCompletionSignal EnableCompletionSignal()
    {
        lock (gate)
        {
            EnsureSetup();
            return completionSignal ??= new();
        }
    }

    private UsbfsUrbQueue Queue() => asyncQueue ??= new(new UsbfsUrbPort(fd),
        AppContext.TryGetSwitch("UsbSharp.Linux.ExperimentalDirectSubmit", out bool direct) && direct,
        completionSignal);

    internal Task<int> TransferAsync(byte number, UsbEndpointDescriptor endpoint, byte[] buffer, int timeoutMs = -1,
        CancellationToken token = default)
        => TransferMemoryAsync(number, endpoint, buffer ?? throw new ArgumentNullException(nameof(buffer)), timeoutMs, token);

    private byte ValidatePipe(byte number, UsbEndpointDescriptor endpoint)
    {
        CheckAdmission(number);
        if (!claimed.Contains(number) || !activeEndpoints.TryGetValue(number, out var snapshot) ||
            !snapshot.ContainsEndpoint(endpoint))
            throw new ArgumentException("Use an active endpoint from the claimed interface in this session.", nameof(endpoint));
        return (endpoint.Attributes & 3) switch
        {
            2 => UsbfsUrbPort.BulkType,
            3 => UsbfsUrbPort.InterruptType,
            _ => throw new NotSupportedException("Only Bulk and Interrupt transfers are supported here.")
        };
    }

    internal Task<int> TransferMemoryAsync(byte number, UsbEndpointDescriptor endpoint, ReadOnlyMemory<byte> buffer,
        int timeoutMs, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        lock (gate)
        {
            byte type = ValidatePipe(number, endpoint);
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            if (buffer.IsEmpty && (endpoint.Address & 0x80) != 0) return Task.FromResult(0);
            if (buffer.IsEmpty || !IsCustom(buffer))
                return Queue().SubmitMemory(type, endpoint.Address, buffer.IsEmpty ? default : buffer,
                    buffer.Length, timeoutMs, token, interfaceNumber: number);
            if (asyncQueue?.IsInlineOwner == true)
                throw new NotSupportedException("The inline experiment requires array memory.");
        }
        return SubmitCustom(number, endpoint, buffer, timeoutMs, token);
    }

    internal UsbfsReceipt TransferReceipt(UsbfsResultSlot slot, byte number, UsbEndpointDescriptor endpoint,
        ReadOnlyMemory<byte> buffer, CancellationToken token)
    {
        if (IsCustom(buffer)) throw new NotSupportedException("Use the Task API for custom memory.");
        lock (gate)
        {
            byte type = ValidatePipe(number, endpoint);
            if (completionSignal is null && asyncQueue?.IsInlineOwner != true)
                throw new InvalidOperationException("Enable the completion signal or run inside the inline owner.");
            return Queue().SubmitReceipt(slot, type, endpoint.Address, buffer, -1, token, number);
        }
    }

    internal Task<int> ControlAsync(byte requestType, byte request, ushort value, ushort index, byte[] buffer,
        int timeoutMs = -1, CancellationToken token = default)
    {
        return ControlMemoryAsync(requestType, request, value, index,
            buffer ?? throw new ArgumentNullException(nameof(buffer)), timeoutMs, token);
    }

    internal Task<int> ControlMemoryAsync(byte requestType, byte request, ushort value, ushort index,
        ReadOnlyMemory<byte> buffer, int timeoutMs, CancellationToken token)
    {
        if (buffer.Length > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (timeoutMs < -1) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
        // Exclude standard operations that bypass this session's configuration/claim model.
        if ((requestType & 0x60) == 0 && (request is 5 or 9 or 11))
            throw new NotSupportedException("Changing address, configuration or alternate setting through the async control path is not supported.");
        if (!buffer.IsEmpty && IsCustom(buffer))
        {
            if (asyncQueue?.IsInlineOwner == true)
                throw new NotSupportedException("The inline experiment requires array memory.");
            return SubmitCustomControl(requestType, request, value, index, buffer, timeoutMs, token);
        }
        return SubmitControl(requestType, request, value, index, buffer, timeoutMs, token, out _);
    }

    private EndpointSnapshot? ControlSnapshot(byte requestType, ushort index)
    {
        int recipient = requestType & 0x1f;
        if (recipient == 1)
        {
            CheckAdmission((byte)index);
            if (activeEndpoints.TryGetValue((byte)index, out var snapshot)) return snapshot;
            throw new InvalidOperationException("Control recipient is not a claimed active interface.");
        }
        if (recipient == 2 && (byte)index is not (0 or 0x80))
        {
            foreach (var (number, snapshot) in activeEndpoints)
                if (snapshot.Endpoints.Any(x => x.Address == (byte)index))
                {
                    CheckAdmission(number);
                    return snapshot;
                }
            throw new InvalidOperationException("Control endpoint is not active.");
        }
        return null;
    }

    private Task<int> SubmitControl(byte requestType, byte request, ushort value, ushort index,
        ReadOnlyMemory<byte> buffer, int timeoutMs, CancellationToken token, out byte? owner)
    {
        lock (gate)
        {
            CheckOpen();
            owner = ControlSnapshot(requestType, index)?.Number;
            if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
            var transfer = new byte[8 + buffer.Length];
            transfer[0] = requestType; transfer[1] = request;
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(2), value);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(4), index);
            BinaryPrimitives.WriteUInt16LittleEndian(transfer.AsSpan(6), (ushort)buffer.Length);
            bool isIn = (requestType & 0x80) != 0;
            if (!isIn && !buffer.IsEmpty) buffer.Span.CopyTo(transfer.AsSpan(8));
            return Queue().SubmitMemory(UsbfsUrbPort.ControlType, 0, transfer, buffer.Length, timeoutMs, token,
                isIn ? System.Runtime.InteropServices.MemoryMarshal.AsMemory(buffer) : default, owner);
        }
    }
}
