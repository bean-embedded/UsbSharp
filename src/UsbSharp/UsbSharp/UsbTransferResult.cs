namespace UsbSharp;

/// <summary>单笔管道传输的结果。失败时保留原生异常，字节数未知时为 null。</summary>
public readonly record struct UsbTransferResult(int? BytesTransferred, UsbException? Error);

public sealed partial class UsbDevice
{
    /// <summary>读取管道并报告实际进度。WinUSB 的超时终态明确返回有效正计数时保留该值。</summary>
    /// <remarks>原生失败通过 Error 报告。取消、参数和生命周期错误仍通过异常报告。</remarks>
    public async Task<UsbTransferResult> ReadWithProgressAsync(UsbEndpoint endpoint, Memory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        try { return new(await ReadAsync(endpoint, buffer, cancellationToken).ConfigureAwait(false), null); }
        catch (UsbException error) { return new(error.BytesTransferred, error); }
    }

    /// <summary>写入管道并报告结果。成功时返回实际字节数，失败时仅报告已确认的实际字节数。</summary>
    public async Task<UsbTransferResult> WriteWithProgressAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken = default)
    {
        try { return new(await WriteAsync(endpoint, buffer, cancellationToken).ConfigureAwait(false), null); }
        catch (UsbException error) { return new(error.BytesTransferred, error); }
    }
}
