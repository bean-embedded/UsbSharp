using System.Runtime.InteropServices;
using UsbSharp.Interop;
using UsbSharp.Transfers;

namespace UsbSharp;

// 内部实验入口。复用正式会话的端点校验、RAW_IO 限制和关闭时的在途计数。
public sealed partial class UsbDevice
{
    internal unsafe (OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
        OverlappedRequest.CancelNative Cancel, Action Release) BindReadExperiment(UsbEndpoint endpoint)
    {
        InterfaceState state;
        lock (_lifecycleSync) state = ValidatePipeEndpointLocked(endpoint, true, WinUsbNative.WinUsb_GetCurrentAlternateSetting);
        return (Submit, _queryAsyncResult, _cancelAsyncRequest, () => ReleasePipeRequest(state, endpoint.PipeId));

        bool Submit(byte* data, uint length, NativeOverlapped* ov)
        {
            lock (_lifecycleSync)
            {
                ValidatePipeEndpointLocked(endpoint, true, WinUsbNative.WinUsb_GetCurrentAlternateSetting);
                state.CheckReader(endpoint.PipeId);
                ValidateRawReadLocked(state, endpoint, checked((int)length));
                RegisterPipeRequest(state, endpoint.PipeId);
                int error;
                try
                {
                    if (WinUsbNative.WinUsb_ReadPipe(state.Handle, endpoint.PipeId, data, length, null, ov)) return true;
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
