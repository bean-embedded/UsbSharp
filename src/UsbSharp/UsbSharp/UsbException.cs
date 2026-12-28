using System.ComponentModel;
using System.Runtime.InteropServices;

namespace UsbSharp;

/// <summary>可跨平台判断的 USB 错误类别。原生信息不足时使用 Unknown。</summary>
public enum UsbError
{
    /// <summary>无法可靠分类。</summary>
    Unknown,
    /// <summary>没有访问权限。</summary>
    AccessDenied,
    /// <summary>找不到设备或路径。</summary>
    DeviceNotFound,
    /// <summary>驱动确认设备断开或关闭。</summary>
    DeviceDisconnected,
    /// <summary>设备或接口正在使用。</summary>
    InterfaceBusy,
    /// <summary>原生层拒绝参数。</summary>
    InvalidParameter,
    /// <summary>设备或驱动超时。</summary>
    Timeout,
    /// <summary>端点停顿。</summary>
    Stall,
    /// <summary>设备返回的数据超出接收范围。</summary>
    Overflow,
    /// <summary>传输或协议错误，不能据此推断拔出。</summary>
    TransferFailed,
    /// <summary>备用设置变更打断了传输。</summary>
    InterfaceChanged,
    /// <summary>此操作不受支持。</summary>
    NotSupported
}

/// <summary>原生错误码所属平台。</summary>
public enum UsbNativeErrorSource
{
    /// <summary>没有原生错误码。</summary>
    None,
    /// <summary>Windows 系统错误。</summary>
    Win32,
    /// <summary>Linux 正 errno，包括取反后的 URB 状态。</summary>
    LinuxErrno
}

/// <summary>USB 操作失败，包含统一分类及未丢失的原生错误信息。</summary>
public sealed class UsbException : IOException
{
    /// <summary>跨平台错误分类。</summary>
    public UsbError Error { get; }
    /// <summary>原始错误码的来源。</summary>
    public UsbNativeErrorSource NativeErrorSource { get; }
    /// <summary>原生错误码，无原生来源时为 0。</summary>
    public int NativeErrorCode { get; }
    /// <summary>失败的操作名。</summary>
    public string Operation { get; }
    /// <summary>相关端点地址，未知或不适用时为空。</summary>
    public byte? PipeId { get; }
    /// <summary>终态报告且通过长度校验的实际进度，未知时为空。</summary>
    public int? BytesTransferred { get; internal init; }

    /// <summary>按原有 Windows 契约从 Win32 错误码创建异常。</summary>
    public UsbException(string operation, int error, byte? pipe = null)
        : this(operation, UsbNativeErrorSource.Win32, error, pipe, error switch
        {
            2 or 3 => UsbError.DeviceNotFound,
            5 => UsbError.AccessDenied,
            32 or 170 => UsbError.InterfaceBusy,
            50 => UsbError.NotSupported,
            87 => UsbError.InvalidParameter,
            121 or 1460 => UsbError.Timeout,
            1167 => UsbError.DeviceDisconnected,
            31 or 995 or 1117 => UsbError.TransferFailed,
            _ => UsbError.Unknown
        }, new Win32Exception(error)) { }

    private UsbException(string operation, UsbNativeErrorSource source, int code, byte? pipe,
        UsbError error, Exception? inner = null)
        : base($"{operation} 失败，{source}={code}，Pipe={pipe?.ToString("X2")}", inner)
        => (Operation, NativeErrorSource, NativeErrorCode, PipeId, Error) = (operation, source, code, pipe, error);

    internal UsbException AsInterfaceChange() =>
        new(Operation, NativeErrorSource, NativeErrorCode, PipeId, UsbError.InterfaceChanged, InnerException)
            { BytesTransferred = BytesTransferred };

    internal static UsbException LinuxError(string operation, int errno, byte? pipe = null, int? progress = null,
        UsbError? reason = null)
    {
        var error = reason ?? (errno switch
        {
            1 or 13 => UsbError.AccessDenied,
            2 when operation == "open" => UsbError.DeviceNotFound,
            19 or 108 => UsbError.DeviceDisconnected,
            16 => UsbError.InterfaceBusy,
            22 => UsbError.InvalidParameter,
            110 => UsbError.Timeout,
            32 => UsbError.Stall,
            75 => UsbError.Overflow,
            5 or 71 or 84 or 104 => UsbError.TransferFailed,
            25 or 95 => UsbError.NotSupported,
            _ => UsbError.Unknown
        });
        return new UsbException(operation, errno == 0 ? UsbNativeErrorSource.None : UsbNativeErrorSource.LinuxErrno,
            errno, pipe, error, errno == 0 ? null : new IOException(Marshal.GetPInvokeErrorMessage(errno)))
            { BytesTransferred = progress };
    }
}
