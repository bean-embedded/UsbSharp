using System.Runtime.InteropServices;
using UsbSharp.Interop;
using UsbSharp.Transfers;

namespace UsbSharp;

// 内部实验入口。复用正式会话的端点校验、RAW_IO 限制和关闭时的在途计数。
public sealed partial class UsbDevice
{
    internal unsafe (OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
        OverlappedRequest.CancelNative Cancel, Action Release) BindReadExperiment(UsbEndpoint endpoint)
        => BindTransferExperiment(endpoint, true);

    internal unsafe (OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
        OverlappedRequest.CancelNative Cancel, Action Release) BindTransferExperiment(UsbEndpoint endpoint, bool? requireIn = null)
    {
        InterfaceState state;
        lock (_lifecycleSync) state = ValidatePipeEndpointLocked(endpoint, requireIn, WinUsbNative.WinUsb_GetCurrentAlternateSetting);
        return (Submit, _queryAsyncResult, _cancelAsyncRequest, () => ReleasePipeRequest(state, endpoint.PipeId));

        bool Submit(byte* data, uint length, NativeOverlapped* ov)
        {
            lock (_lifecycleSync)
            {
                ValidatePipeEndpointLocked(endpoint, requireIn, WinUsbNative.WinUsb_GetCurrentAlternateSetting);
                state.CheckReader(endpoint.PipeId);
                if (endpoint.IsIn) ValidateRawReadLocked(state, endpoint, checked((int)length));
                RegisterPipeRequest(state, endpoint.PipeId);
                int error;
                try
                {
                    bool accepted = endpoint.IsIn
                        ? WinUsbNative.WinUsb_ReadPipe(state.Handle, endpoint.PipeId, data, length, null, ov)
                        : WinUsbNative.WinUsb_WritePipe(state.Handle, endpoint.PipeId, data, length, null, ov);
                    if (accepted) return true;
                    error = Marshal.GetLastPInvokeError();
                }
                catch { ReleasePipeRequest(state, endpoint.PipeId); throw; }
                if (error != NativeConstants.ERROR_IO_PENDING) ReleasePipeRequest(state, endpoint.PipeId);
                Marshal.SetLastPInvokeError(error);
                return false;
            }
        }
    }
}
