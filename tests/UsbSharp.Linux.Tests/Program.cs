using UsbSharp;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using UsbSharp.Linux;

if (args is ["gadget-l2"])
{
    await GadgetCases.Run();
    return 0;
}
if (args is ["verify", var abi])
{
    using var json = JsonDocument.Parse(File.ReadAllText(abi));
    void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); }
    var layout = json.RootElement;
    Check(layout.GetProperty("size").GetInt64() == Marshal.SizeOf<ControlTransfer>(), "ctrltransfer size");
    foreach (var field in new[] { "Type", "Request", "Value", "Index", "Length", "Timeout", "Data" })
        Check(layout.GetProperty(field).GetInt64() == Marshal.OffsetOf<ControlTransfer>(field).ToInt64(), field);
    Check(layout.GetProperty("control").GetUInt32() == UsbfsNative.Control, "USBDEVFS_CONTROL");
    Check(layout.GetProperty("claim").GetUInt32() == UsbfsNative.Claim, "USBDEVFS_CLAIMINTERFACE");
    Check(layout.GetProperty("release").GetUInt32() == UsbfsNative.Release, "USBDEVFS_RELEASEINTERFACE");
    Check(layout.GetProperty("flags").GetInt32() == UsbfsNative.OpenFlags, "open flags");
    void Layout<T>(string name) where T : struct
    {
        var native = layout.GetProperty(name);
        Check(native.GetProperty("size").GetInt64() == Marshal.SizeOf<T>(), name + " size");
        foreach (var field in native.EnumerateObject())
            if (field.Name != "size") Check(field.Value.GetInt64() == Marshal.OffsetOf<T>(field.Name).ToInt64(), field.Name);
    }
    Layout<UsbfsUrb>("urb");
    Layout<UsbfsPollFd>("poll");
    Layout<UsbfsSetInterface>("setInterface");
    Check(layout.GetProperty("setInterfaceRequest").GetUInt32() == UsbfsNative.SetInterfaceRequest, "USBDEVFS_SETINTERFACE");
    foreach (var (name, expected) in new (string, uint)[] { ("submit", UsbfsUrbPort.SubmitUrb), ("discard", UsbfsUrbPort.DiscardUrb),
        ("reap", UsbfsUrbPort.ReapUrb), ("caps", UsbfsUrbPort.GetCapabilities), ("reapAfterDisconnect", UsbfsUrbPort.ReapAfterDisconnect),
        ("eventFlags", UsbfsUrbPort.EventFlags), ("in", (uint)UsbfsUrbPort.In), ("out", (uint)UsbfsUrbPort.Out), ("err", (uint)UsbfsUrbPort.Err),
        ("hup", (uint)UsbfsUrbPort.Hup), ("invalid", (uint)UsbfsUrbPort.Invalid), ("bulkType", UsbfsUrbPort.BulkType),
        ("interruptType", UsbfsUrbPort.InterruptType), ("controlType", UsbfsUrbPort.ControlType) })
        Check(layout.GetProperty(name).GetUInt32() == expected, name);
    Console.WriteLine("PASS Linux C headers vs managed ABI: control, URB, pollfd, ioctl requests and event flags");
    string temp = Directory.CreateTempSubdirectory("usbsharp-l1-").FullName;
    try
    {
        void Fixture(string entry, string product)
        {
            string path = Directory.CreateDirectory(Path.Combine(temp, entry)).FullName;
            foreach (var (k,v) in new[] { ("idVendor","34b7"), ("idProduct",product), ("busnum","1"), ("devnum","23") })
                File.WriteAllText(Path.Combine(path, k), v + "\n");
        }
        Fixture("1-6", "6877"); Fixture("1-6:1.0", "6877"); Fixture("1-7", "abcd");
        Directory.CreateDirectory(Path.Combine(temp, "removed"));
        var snapshot = UsbfsDeviceInfo.Find(0x34b7, 0x6877, temp).Single();
        Check(snapshot.Node == "/dev/bus/usb/001/023" && snapshot.Topology == "1-6", "sysfs snapshot");
        Check(UsbfsDeviceInfo.Find(1, 2, Path.Combine(temp, "absent")).Count == 0, "absent bus");
        void Error(string path, int errno)
        {
            try { using var ignored = UsbfsSession.Open(snapshot with { Node = path }); }
            catch (UsbException ex) when (ex.NativeErrorCode == errno) { return; }
            throw new Exception($"Expected errno {errno}");
        }
        Error(Path.Combine(temp, "absent"), 2); // ENOENT
        Error("/dev/null", 25); // ENOTTY on real libc ioctl after open
        string denied = Path.Combine(temp, "denied");
        File.WriteAllText(denied, "");
        if (OperatingSystem.IsLinux()) File.SetUnixFileMode(denied, UnixFileMode.None);
        Error(denied, 13); // EACCES: verifier intentionally runs as a non-root user
        Console.WriteLine("PASS sysfs snapshots and libc ENOENT, ENOTTY, EACCES");
    }
    finally { Directory.Delete(temp, recursive: true); }
    BoardUrbCases.VerifyVersions();
    foreach (var (errno, error) in new[] { (13, UsbError.AccessDenied), (16, UsbError.InterfaceBusy),
             (19, UsbError.DeviceDisconnected), (108, UsbError.DeviceDisconnected), (71, UsbError.TransferFailed),
             (32, UsbError.Stall), (75, UsbError.Overflow), (110, UsbError.Timeout), (45678, UsbError.Unknown) })
    {
        var ex = UsbException.LinuxError("usbfs URB completion", errno, 0x82, 7);
        Check(ex.Error == error && ex.NativeErrorSource == UsbNativeErrorSource.LinuxErrno &&
            ex.NativeErrorCode == errno && ex.BytesTransferred == 7 && ex.PipeId == 0x82, $"errno mapping {errno}");
    }
    Check(UsbException.LinuxError("open", 2).Error == UsbError.DeviceNotFound &&
          UsbException.LinuxError("usbfs URB completion", 2).Error != UsbError.DeviceNotFound, "ENOENT context");
    Check(new UsbException("WinUsb_ReadPipe", 121, 0x82) is { Error: UsbError.Timeout,
        NativeErrorSource: UsbNativeErrorSource.Win32, BytesTransferred: null }, "Win32 timeout");
    Console.WriteLine("PASS error mapping, operation-dependent ENOENT and partial progress");
    SessionCases.Run();
    await UrbCases.Run();
    return 0;
}
if (args.Length is 3 or 5 && args[0] == "probe" && ushort.TryParse(args[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort vid) &&
    ushort.TryParse(args[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort pid))
{
    byte? number = null;
    if (args.Length == 5)
    {
        if (args[3] != "--claim" || !byte.TryParse(args[4], NumberStyles.None, CultureInfo.InvariantCulture, out byte n)) return 2;
        number = n;
    }
    var matches = UsbfsDeviceInfo.Find(vid, pid);
    if (matches.Count != 1) { Console.Error.WriteLine($"Expected one {vid:x4}:{pid:x4} device, found {matches.Count}; nothing opened."); return 3; }
    using var device = UsbfsSession.Open(matches[0]);
    var config = device.ActiveConfiguration();
    Console.WriteLine($"{matches[0].Node} topology={matches[0].Topology} {vid:x4}:{pid:x4} active={config?.ConfigurationValue} interfaces={string.Join(',', config?.Interfaces.Select(x => x.InterfaceNumber) ?? [])}");
    if (number is byte iface)
    {
        if (config?.Interfaces.Any(x => x.InterfaceNumber == iface) != true) throw new InvalidOperationException("No such interface in the active configuration.");
        device.Claim(iface); device.Release(iface);
        Console.WriteLine($"PASS claim/release bInterfaceNumber={iface}");
    }
    return 0;
}
if (args is ["board-receipt" or "board-inline", "6632" or "6877"])
{
    await BoardUrbCases.Receipts(args[1] == "6632" ? (ushort)0x6632 : (ushort)0x6877, args[0] == "board-inline");
    return 0;
}
if (args is ["board-l2" or "board-l2-cancel" or "board-l2-depth4" or "board-l2-disconnect", ..] &&
    (args.Length == 1 || args is [_, "6632" or "6877"]))
{
    await BoardUrbCases.Run(args[0], args is [_, "6632"] ? (ushort)0x6632 : (ushort)0x6877);
    return 0;
}
Console.Error.WriteLine("verify <abi.json> | gadget-l2 | board-receipt|board-inline 6632|6877 | board-l2[-cancel|-depth4|-disconnect] [6632|6877] | probe <VID hex> <PID hex> [--claim <bInterfaceNumber decimal>]");
return 2;
