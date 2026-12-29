using System.Runtime.InteropServices;
using UsbSharp.Interop;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

sealed partial class UsbDevice
{
    private Dictionary<byte, UsbClaimedInterface>? claims;

    /// <summary>按接口号声明当前 WinUSB 功能中的接口，重复调用返回同一视图。</summary>
    public UsbClaimedInterface ClaimInterface(byte interfaceNumber)
    {
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            claims ??= [];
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
