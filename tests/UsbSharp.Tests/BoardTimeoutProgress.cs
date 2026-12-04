using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Discovery;

internal static class BoardTimeoutProgress
{
    // 验证失败时的原生计数与实际载荷是否一致。仅用于 USB2CANFD 板卡显式验收。
    internal static async Task RunAsync()
    {
        var info = UsbDeviceEnumerator.Enumerate(0x34B7, 0x6877).Single();
        Check.True(UsbDeviceEnumerator.MatchesWinUsbArrival(info.DevicePath, 0x34B7, 0x6877));
        Check.True(!UsbDeviceEnumerator.MatchesWinUsbArrival(info.DevicePath, 0x34B7, 0x6876));
        await using var device = info.Open();
        var endpoints = device.GetAssociatedInterface(0).QueryEndpoints();
        var input = endpoints.Single(e => e.PipeId == 0x82);
        var output = endpoints.Single(e => e.PipeId == 0x02);
        var timeout = device.GetPipeTimeoutMilliseconds(input);
        var ignore = device.GetPipePolicy(input, UsbBooleanPipePolicy.IgnoreShortPackets);
        try
        {
            device.SetPipeTimeoutMilliseconds(input, 250);
            device.SetPipePolicy(input, UsbBooleanPipePolicy.IgnoreShortPackets, true);
            for (int round = 0; round < 6; round++)
            {
                bool send = round % 2 != 0;
                byte[] buffer = Enumerable.Repeat((byte)0xcc, 1024).ToArray();
                uint? reported = null;
                var read = round < 4 ? Start() : device.ReadWithProgressAsync(input, buffer);
                if (send)
                {
                    byte[] request = Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion);
                    if (await device.WriteAsync(output, request) != request.Length) throw new IOException("GET_VERSION 短写。");
                }
                var result = await read;
                if (result.Error?.NativeErrorCode != 121) throw new IOException("预期管道超时。", result.Error);
                int payload = 0;
                if (send)
                {
                    int length = 8 + System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(3));
                    Usb2CanFdProtocol.DescribeVersion(Usb2CanFdProtocol.ParseReply(6, buffer.AsSpan(0, length)));
                    payload = length;
                }
                int? expected = send ? payload : null;
                Check.Equal(expected, result.BytesTransferred);
                Console.WriteLine($"GET_VERSION={send} Win32=121 原生计数={reported?.ToString() ?? "未截取"} 公开结果={result.BytesTransferred?.ToString() ?? "未知"} 已校验字节={payload}");

                async Task<UsbTransferResult> Start()
                {
                    Task<int> pending;
                    unsafe
                    {
                        pending = device.TransferAsyncCore(input, buffer, true, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
                        WinUsbNative.WinUsb_ReadPipe, Query);
                    }
                    try { return new(await pending, null); }
                    catch (UsbException ex) { return new(ex.ReportedReadBytes, ex); }
                }
                unsafe bool Query(nint h, NativeOverlapped* ov, out uint count)
                {
                    bool ok = WinUsbNative.WinUsb_GetOverlappedResult(h, ov, out count, false);
                    int error = Marshal.GetLastPInvokeError();
                    if (!ok && error == 121) reported = count;
                    Marshal.SetLastPInvokeError(error);
                    return ok;
                }
            }
        }
        finally
        {
            try { device.SetPipePolicy(input, UsbBooleanPipePolicy.IgnoreShortPackets, ignore); }
            finally { device.SetPipeTimeoutMilliseconds(input, timeout); }
        }
    }
}
