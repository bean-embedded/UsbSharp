using System.Runtime.InteropServices;
using UsbSharp.Interop;
using UsbSharp.Transfers;

namespace UsbSharp;

/// <summary>控制请求的类别，按 USB bmRequestType 编码。</summary>
public enum UsbRequestType : byte
{
    /// <summary>USB 标准请求。</summary>
    Standard,
    /// <summary>设备类定义的请求。</summary>
    Class,
    /// <summary>厂商定义的请求。</summary>
    Vendor
}
/// <summary>控制请求接收方。</summary>
public enum UsbRequestRecipient : byte
{
    /// <summary>整台设备。</summary>
    Device,
    /// <summary>所选接口。</summary>
    Interface,
    /// <summary>所选接口上的端点。</summary>
    Endpoint,
    /// <summary>协议定义的其他接收方。</summary>
    Other
}

public sealed partial class UsbInterface
{
    /// <summary>在关联接口上接收 EP0 应答。接口或端点地址放在 index 低字节。</summary>
    public Task<int> ControlReadAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request, ushort value,
        ushort index, Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        _device.ControlAsync(AssociatedIndex, true, type, recipient, request, value, index, buffer, cancellationToken);

    /// <summary>向关联接口或其端点发送 EP0 请求，返回实际字节数。</summary>
    public Task<int> ControlWriteAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request, ushort value,
        ushort index, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        _device.ControlAsync(AssociatedIndex, false, type, recipient, request, value, index, buffer, cancellationToken);
}

public sealed partial class UsbDevice
{
    /// <summary>异步接收控制传输数据，返回实际长度。原始任务完成后可复用缓冲区。</summary>
    public Task<int> ControlReadAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request, ushort value,
        ushort index, Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ControlAsync(null, true, type, recipient, request, value, index, buffer, cancellationToken);

    /// <summary>异步发送控制请求，支持零数据阶段。原始任务完成前保持缓冲区不变。</summary>
    public Task<int> ControlWriteAsync(UsbRequestType type, UsbRequestRecipient recipient, byte request, ushort value,
        ushort index, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
        ControlAsync(null, false, type, recipient, request, value, index, buffer, cancellationToken);

    internal unsafe Task<int> ControlAsync(byte? associated, bool input, UsbRequestType type, UsbRequestRecipient recipient,
        byte request, ushort value, ushort index, ReadOnlyMemory<byte> buffer, CancellationToken token,
        ControlTransferNative? transfer = null, OverlappedRequest.QueryNative? query = null, OverlappedRequest.CancelNative? cancel = null)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<int>(token);
        if (type > UsbRequestType.Vendor) throw new ArgumentOutOfRangeException(nameof(type));
        if (recipient > UsbRequestRecipient.Other) throw new ArgumentOutOfRangeException(nameof(recipient));
        if (buffer.Length > 4096) throw new ArgumentOutOfRangeException(nameof(buffer));
        if (associated.HasValue && recipient is UsbRequestRecipient.Device or UsbRequestRecipient.Other)
            throw new ArgumentException("请通过 UsbDevice 发送此接收方的请求。", nameof(recipient));
        bool setInterface = type == UsbRequestType.Standard && recipient == UsbRequestRecipient.Interface && request == 11;
        InterfaceState state;
        long generation;
        lock (_lifecycleSync)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            state = GetInterfaceStateLocked(associated);
            state.CheckAvailable();
            generation = state.Generation;
            if (recipient is UsbRequestRecipient.Interface or UsbRequestRecipient.Endpoint)
                ValidateControlIndex(state, recipient, index);
            if (setInterface)
            {
                if (input || value > 255 || index > 255 || !buffer.IsEmpty) throw new ArgumentException("SET_INTERFACE 需要 OUT、单字节设置值和接口号以及空数据阶段。");
                return AsZero(SetAlternateSettingCore(associated, (byte)value, WinUsbNative.WinUsb_SetCurrentAlternateSetting,
                    WinUsbNative.WinUsb_AbortPipe, token));
            }
        }
        WinUsbSetupPacket setup = new()
        {
            RequestType = (byte)((input ? 0x80 : 0) | ((int)type << 5) | (int)recipient),
            Request = request,
            Value = value,
            Index = index,
            Length = (ushort)buffer.Length
        };
        try
        {
            var operation = new ControlSubmission(this, state, generation, setup, buffer, token, transfer ?? WinUsbNative.WinUsb_ControlTransfer);
            return operation.StartWithNotifications(operation, ControlSubmission.Submit, query ?? _queryAsyncResult,
                null, token, cancel ?? _cancelAsyncRequest);
        }
        catch (Exception ex) { return OverlappedRequest.FailedTask(ex); }
    }

    private static async Task<int> AsZero(Task task) { await task.ConfigureAwait(false); return 0; }

    private static void ValidateControlIndex(InterfaceState state, UsbRequestRecipient recipient, ushort index)
    {
        if (recipient == UsbRequestRecipient.Interface)
        {
            byte number;
            if (state.View is { } associated) number = associated.InterfaceNumber;
            else
            {
                if (!WinUsbNative.WinUsb_QueryInterfaceSettings(state.Handle, 0, out var first))
                    throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());
                number = first.InterfaceNumber;
            }
            if ((byte)index != number) throw new ArgumentException("wIndex 低字节与目标接口号不符。", nameof(index));
            return;
        }
        byte address = (byte)index;
        if (address is 0 or 0x80) return; // 默认控制端点没有非零管道描述符。
        if (!WinUsbNative.WinUsb_GetCurrentAlternateSetting(state.Handle, out byte setting))
            throw new UsbException("WinUsb_GetCurrentAlternateSetting", Marshal.GetLastPInvokeError());
        for (int i = 0; i <= byte.MaxValue; i++)
        {
            if (!WinUsbNative.WinUsb_QueryInterfaceSettings(state.Handle, (byte)i, out var descriptor))
                throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());
            if (descriptor.AlternateSetting != setting) continue;
            for (int p = 0; p < descriptor.NumEndpoints; p++)
            {
                if (!WinUsbNative.WinUsb_QueryPipe(state.Handle, (byte)i, (byte)p, out var pipe))
                    throw new UsbException("WinUsb_QueryPipe", Marshal.GetLastPInvokeError());
                if (pipe.PipeId == address) return;
            }
            break;
        }
        throw new ArgumentException("wIndex 低字节不是目标接口当前设置的端点地址。", nameof(index));
    }

    private sealed class ControlSubmission(UsbDevice device, InterfaceState state, long generation, WinUsbSetupPacket setup,
        ReadOnlyMemory<byte> buffer, CancellationToken token, ControlTransferNative transfer)
        : OverlappedRequest(buffer, "WinUsb_ControlTransfer", 0, device)
    {
        private readonly UsbDevice _owner = device;
        private bool _admitted;
        internal static unsafe bool Submit(ControlSubmission op, byte* data, uint length, NativeOverlapped* ov) => op.StartControl(data, length, ov);
        private unsafe bool StartControl(byte* data, uint length, NativeOverlapped* ov)
        {
            int error;
            lock (_owner._lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(_owner.IsDisposed, _owner);
                state.CheckAvailable();
                if (state.Generation != generation) throw new InvalidOperationException("准备控制传输期间接口设置已变化。");
                token.ThrowIfCancellationRequested();
                lock (_owner._requestSync) { state.ActiveControls++; _owner._activeRequests++; }
                _admitted = true;
                if (transfer(state.Handle, setup, data, length, null, ov)) return true;
                error = Marshal.GetLastPInvokeError();
            }
            Marshal.SetLastPInvokeError(error);
            return false;
        }
        protected override void OnReleased()
        {
            if (!_admitted) return;
            lock (_owner._requestSync)
            {
                state.ActiveControls--;
                if (state.ActiveControls == 0 && state.ActivePipes.Count == 0) state.Drained?.TrySetResult();
                _owner._activeRequests--;
                _owner.SignalDeviceDrainedLocked();
            }
        }
    }
}
