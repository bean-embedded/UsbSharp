internal static class Usb2CanFdProtocolTests
{
    // 固定线向量不调用待测 CRC 生成。最短有效版本应答没有构建字符串。
    private const string VersionReply = "A506000600415553020000D3AC5A";
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("USB2CANFD: 无载荷查询与线向量一致", QueryVectors),
        ("USB2CANFD: 按实际长度解析无构建信息的版本", MinimalVersion),
        ("USB2CANFD: 拒绝错命令、NACK、坏 CRC 和长度不符", RejectInvalidReply),
    ];

    private static void QueryVectors()
    {
        Check.Equal("A5060000E0015A", Convert.ToHexString(Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetVersion)));
        Check.Equal("A5160000E1C45A", Convert.ToHexString(Usb2CanFdProtocol.BuildQuery(Usb2CanFdProtocol.GetModuleInfo)));
    }

    private static void MinimalVersion()
    {
        var payload = Usb2CanFdProtocol.ParseReply(Usb2CanFdProtocol.GetVersion, Convert.FromHexString(VersionReply));
        Check.Equal("AUS 2.0.0", Usb2CanFdProtocol.DescribeVersion(payload));
    }

    private static void RejectInvalidReply()
    {
        byte[] valid = Convert.FromHexString(VersionReply);
        Check.Throws<InvalidDataException>(() => Usb2CanFdProtocol.ParseReply(22, valid));
        Check.Throws<InvalidDataException>(() => Usb2CanFdProtocol.ParseReply(6, Convert.FromHexString("A50601000051485A")));
        byte[] corrupt = (byte[])valid.Clone();
        corrupt[8] ^= 1;
        Check.Throws<InvalidDataException>(() => Usb2CanFdProtocol.ParseReply(6, corrupt));
        // 提高声明的长度，保持帧头尾完整。
        valid[3]++;
        Check.Throws<InvalidDataException>(() => Usb2CanFdProtocol.ParseReply(6, valid));
    }
}
