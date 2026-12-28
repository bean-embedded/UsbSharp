// The same consumer source is compiled for both target frameworks.
using UsbSharp;
using UsbSharp.Discovery;

if (args is not (["board" or "gadget" or "list"] or ["board" or "list", "6877" or "6632"]))
{
    Console.Error.WriteLine("Use list [6877|6632], board [6877|6632] (GET_VERSION), or gadget (only inside the test VM).");
    return 2;
}
bool gadget = args[0] == "gadget";
ushort product = args is [_, "6877"] ? (ushort)0x6877 : (ushort)0x6632;
var matches = gadget ? UsbDiscovery.Find(0xf055, 0x1102) : UsbDiscovery.Find(0x34b7, product);
if (args[0] == "list")
{
    Console.WriteLine($"Found {matches.Count} device matches.");
    return 0;
}
if (gadget) ProbeChecks.RequireVirtualController(matches.Single());
if (matches.Count != 1) throw new InvalidOperationException("Select exactly one device for this test.");
await using var device = matches.Single().Open();
var descriptor = device.ReadDeviceDescriptor();
var config = device.ReadActiveConfiguration() ?? throw new IOException("Device is not configured.");
byte number = gadget ? (byte)0 : (byte)1;
if (!config.Interfaces.Any(i => i.InterfaceNumber == number)) throw new InvalidDataException("Interface missing");
var claim = device.ClaimInterface(number);
if (!ReferenceEquals(claim, device.ClaimInterface(number)) || claim.InterfaceNumber != number)
    throw new InvalidOperationException("Claim returned the wrong interface or is not idempotent.");
var endpoints = claim.QueryActiveEndpoints();
var input = endpoints.Single(e => e.IsIn);
var output = endpoints.Single(e => e.IsOut);
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
CancellationToken token = deadline.Token;
byte[] raw = new byte[18];
int bytes = await device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 6, 0x0100, 0, raw, token);
var wire = UsbSharp.Descriptors.UsbDeviceDescriptor.Parse(raw.AsSpan(0, bytes));
Console.WriteLine($"GET_DESCRIPTOR {bytes} B, iProduct descriptor={descriptor.ProductIndex} control={wire.ProductIndex}");
ProbeChecks.VerifyDescriptor(device, descriptor, raw);
if (gadget)
{
    if (input.TransferType != UsbTransferType.Interrupt || input.AlternateSetting != 0)
        throw new InvalidDataException("Expected setting zero.");
    try
    {
        await device.ControlReadAsync(UsbRequestType.Vendor, UsbRequestRecipient.Device, 0x5b, 0, 0, new byte[1], token);
        throw new Exception("Expected control STALL");
    }
    catch (UsbException error) when (error.Error == UsbError.Stall && error.NativeErrorSource == UsbNativeErrorSource.LinuxErrno &&
        error.NativeErrorCode == 32 && error.BytesTransferred == 0) { }
    using var tracked = new ProbeBuffer(input.MaximumPacketSize);
    var interrupted = device.ReadAsync(input, tracked.Slice, token);
    if (await device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 8, 0, 0, new byte[1], token) != 1 ||
        interrupted.IsCompleted) throw new InvalidOperationException("Expected live custom read");
    await claim.SetAlternateSettingAsync(7);
    tracked.Check(1);
    try { await interrupted; throw new Exception("Expected interrupted read"); }
    catch (UsbException error) when (error.Error == UsbError.InterfaceChanged && error.NativeErrorSource == UsbNativeErrorSource.LinuxErrno &&
        error.NativeErrorCode is 2 or 104 && error.PipeId == input.PipeId) { }
    Console.WriteLine("PASS portable error classification and custom memory during setting change");
    try { await device.ReadAsync(input, Memory<byte>.Empty, token); throw new Exception("Stale endpoint accepted."); }
    catch (ArgumentException) { }
    catch (InvalidOperationException) { }
    endpoints = claim.QueryActiveEndpoints();
    input = endpoints.Single(e => e.IsIn && e.AlternateSetting == 7);
    output = endpoints.Single(e => e.IsOut && e.AlternateSetting == 7);
    using var start = new ProbeBuffer(1);
    start.Slice.Span[0] = 0xa5;
    if (await device.ControlWriteAsync(UsbRequestType.Vendor, UsbRequestRecipient.Device, 0x5a, 3, 7, start.Slice, token) != 1)
        throw new IOException("Short control write.");
    start.Check(1);
}
else if (input.PipeId != 0x82 || output.PipeId != 0x02 ||
         input.TransferType != UsbTransferType.Bulk || output.TransferType != UsbTransferType.Bulk)
    throw new InvalidDataException("Unexpected command endpoints.");

string? firmware = null;
int count = gadget ? 3 : 32;
for (int i = 0; i < count; i++)
{
    byte[] command = gadget ? new byte[] { 7, (byte)i, 0x55 } : Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
    byte[] packet = new byte[input.MaximumPacketSize + 2];
    packet[0] = packet[^1] = 0xcc;
    var pending = device.ReadAsync(input, packet.AsMemory(1, packet.Length - 2), token);
    try
    {
        if (await device.WriteAsync(output, command, token) != command.Length) throw new IOException("Short OUT");
    }
    catch
    {
        deadline.Cancel();
        await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        throw;
    }
    int length = await pending;
    if (packet[0] != 0xcc || packet[^1] != 0xcc) throw new IOException("Buffer overrun");
    var payload = packet.AsSpan(1, length);
    if (gadget)
    {
        if (!payload.SequenceEqual(command)) throw new IOException("Unexpected echo");
    }
    else
    {
        var version = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, payload);
        string identity = Usb2CanFdProtocol.DescribeVersion(version, descriptor.ProductId);
        firmware ??= identity;
        if (firmware != identity) throw new InvalidDataException("Firmware identity changed.");
    }
}
if (!gadget)
{
    Console.WriteLine($"Firmware {firmware}");
    using var third = CancellationTokenSource.CreateLinkedTokenSource(token);
    var buffers = Enumerable.Range(0, 4).Select(_ => new byte[512]).ToArray();
    var reads = buffers.Select((b, i) => device.ReadAsync(input, b, i == 2 ? third.Token : token)).ToArray();
    byte[] configured = new byte[1];
    if (await device.ControlReadAsync(UsbRequestType.Standard, UsbRequestRecipient.Device, 8, 0, 0, configured, token) != 1 ||
        configured[0] != config.ConfigurationValue || reads.Any(x => x.IsCompleted))
        throw new InvalidDataException("Expected four outstanding reads.");
    third.Cancel();
    try { await reads[2]; throw new Exception("Third read unexpectedly succeeded."); }
    catch (OperationCanceledException error) when (error.CancellationToken == third.Token) { }
    byte[] query = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
    foreach (int slot in new[] { 0, 1, 3 })
    {
        if (reads[slot].IsCompleted || await device.WriteAsync(output, query, token) != query.Length)
            throw new IOException("Unrelated read ended early or OUT was short.");
        int n = await reads[slot];
        var reply = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, buffers[slot].AsSpan(0, n));
        if (Usb2CanFdProtocol.DescribeVersion(reply, descriptor.ProductId) != firmware)
            throw new InvalidDataException("Wrong version response");
    }
    Console.WriteLine("PASS portable depth 4: third canceled with original token, slots 1/2/4 verified");
    await MemoryCases.Run(device, input, output, token);
}
Console.WriteLine($"PASS portable consumer {descriptor.VendorId:x4}:{descriptor.ProductId:x4} interface={number} setting={input.AlternateSetting} transfers={count} verified replies");
return 0;
