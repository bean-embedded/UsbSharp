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
