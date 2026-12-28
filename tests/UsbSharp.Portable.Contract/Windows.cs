// Compile the proposed additions against the unmodified Windows implementation.
using System.Runtime.InteropServices;
using UsbSharp.Interop;

namespace UsbSharp;

public sealed partial class UsbDevice
{
    private readonly Dictionary<byte, UsbClaimedInterface> claims = [];

    public UsbClaimedInterface ClaimInterface(byte interfaceNumber)
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            if (claims.TryGetValue(interfaceNumber, out var existing)) return existing;
            if (!WinUsbNative.WinUsb_QueryInterfaceSettings(_interfaceHandle, 0, out var initial))
                throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());
            if (initial.InterfaceNumber == interfaceNumber)
                return claims[interfaceNumber] = new(this, interfaceNumber, null);

            for (int index = 0; index <= byte.MaxValue; index++)
            {
                UsbInterface view;
                try { view = GetAssociatedInterface((byte)index); }
                catch (UsbException ex) when (ex.NativeErrorCode == NativeConstants.ERROR_NO_MORE_ITEMS &&
                    ex.Operation == "WinUsb_GetAssociatedInterface") { break; }
                if (view.InterfaceNumber == interfaceNumber)
                    return claims[interfaceNumber] = new(this, interfaceNumber, view);
            }
            throw new KeyNotFoundException("The WinUSB function does not expose this interface.");
        }
    }

    internal IReadOnlyList<UsbEndpoint> QueryActive(byte? associated)
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            var state = GetInterfaceStateLocked(associated);
            state.CheckAvailable();
            if (!WinUsbNative.WinUsb_GetCurrentAlternateSetting(state.Handle, out byte current))
                throw new UsbException("WinUsb_GetCurrentAlternateSetting", Marshal.GetLastPInvokeError());
            for (int i = 0; i <= byte.MaxValue; i++)
            {
                if (!WinUsbNative.WinUsb_QueryInterfaceSettings(state.Handle, (byte)i, out var descriptor))
                    throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());
                if (descriptor.AlternateSetting == current)
                    return QueryEndpointsCore((byte)i, WinUsbNative.WinUsb_QueryInterfaceSettings,
                        WinUsbNative.WinUsb_QueryPipe, associated);
            }
            throw new InvalidDataException("Active setting not found.");
        }
    }
}

public sealed class UsbClaimedInterface
{
    private readonly UsbDevice device;
    private readonly UsbInterface? associated;
    internal UsbClaimedInterface(UsbDevice device, byte number, UsbInterface? associated)
        => (this.device, InterfaceNumber, this.associated) = (device, number, associated);
    public byte InterfaceNumber { get; }
    public IReadOnlyList<UsbEndpoint> QueryActiveEndpoints() => device.QueryActive(associated?.AssociatedIndex);
    public Task SetAlternateSettingAsync(byte settingNumber) =>
        associated is null ? device.SetAlternateSettingAsync(settingNumber) : associated.SetAlternateSettingAsync(settingNumber);
}

internal static class ProbeChecks
{
    internal static void RequireVirtualController(Discovery.UsbDeviceMatch match)
        => throw new PlatformNotSupportedException("Gadget mode requires the isolated Linux test VM.");

    internal static void VerifyDescriptor(UsbDevice device, Descriptors.UsbDeviceDescriptor descriptor, byte[] control)
    {
        var wire = Descriptors.UsbDeviceDescriptor.Parse(control);
        if (wire != descriptor)
        {
            // On the measured S board WinUSB's descriptor API reports a different product string index.
            if (wire with { ProductIndex = descriptor.ProductIndex } != descriptor ||
                descriptor.ProductId != 0x6877 || descriptor.ProductIndex != 4 || wire.ProductIndex != 2)
                throw new InvalidDataException("Unexpected device descriptor difference.");
            Console.WriteLine("Observed Windows S-board iProduct difference, verifying the control reply independently.");
        }
        var direct = new byte[18];
        if (device.ControlTransfer(0x80, 6, 0x0100, 0, direct) != 18 || !direct.AsSpan().SequenceEqual(control))
            throw new InvalidDataException("Synchronous and asynchronous GET_DESCRIPTOR differ.");
        Console.WriteLine($"ControlTransfer and ControlReadAsync matched 18 bytes: {Convert.ToHexString(control)}");
        Console.WriteLine($"Windows completion: {(device.UsesThreadPoolIo ? "IOCP" : "events")}");
    }
}
