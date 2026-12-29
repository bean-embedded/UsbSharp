using UsbSharp;
using UsbSharp.Descriptors;
using UsbSharp.Discovery;

internal static class ProbeChecks
{
    internal static void RequireVirtualController(UsbDeviceMatch match)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var device = Directory.EnumerateDirectories("/sys/bus/usb/devices")
            .Where(p => File.Exists(Path.Combine(p, "idVendor")) &&
                File.ReadAllText(Path.Combine(p, "idVendor")).Trim() == "f055" &&
                File.ReadAllText(Path.Combine(p, "idProduct")).Trim() == "1102").Single();
        int bus = int.Parse(File.ReadAllText(Path.Combine(device, "busnum")));
        int address = int.Parse(File.ReadAllText(Path.Combine(device, "devnum")));
        if (match.DevicePath != $"/dev/bus/usb/{bus:D3}/{address:D3}" ||
            Directory.ResolveLinkTarget(device, true)?.FullName.Contains("/dummy_hcd.0/", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Gadget mode requires the isolated Linux test VM.");
    }

    internal static void VerifyDescriptor(UsbDevice device, UsbDeviceDescriptor descriptor, byte[] control)
    {
        var wire = UsbDeviceDescriptor.Parse(control);
        if (wire != descriptor &&
            (!OperatingSystem.IsWindows() || wire with { ProductIndex = descriptor.ProductIndex } != descriptor ||
             descriptor.ProductId != 0x6877 || descriptor.ProductIndex != 4 || wire.ProductIndex != 2))
            throw new InvalidDataException("Unexpected descriptor difference.");
#if WINDOWS
        var direct = new byte[18];
        if (device.ControlTransfer(0x80, 6, 0x0100, 0, direct) != 18 || !direct.AsSpan().SequenceEqual(control))
            throw new InvalidDataException("Control reads differ.");
#endif
        var assembly = typeof(UsbDevice).Assembly;
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(assembly.Location)));
        Console.WriteLine($"UsbSharp={hash} OS={Environment.OSVersion.Platform}");
        if (OperatingSystem.IsWindows())
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
            object engine = typeof(UsbDevice).GetField("windows", flags)?.GetValue(device) ?? device;
            var iocp = (bool)engine.GetType().GetProperty("UsesThreadPoolIo", flags)!.GetValue(engine)!;
            if (iocp != (AppContext.TryGetSwitch("UsbSharp.WinUsb.UseThreadPoolIo", out var enabled) && enabled))
                throw new InvalidOperationException("Unexpected Windows completion backend.");
            Console.WriteLine($"Windows completion: {(iocp ? "IOCP" : "events")}");
        }
    }
}
