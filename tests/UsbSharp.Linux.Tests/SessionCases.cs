using Microsoft.Win32.SafeHandles;
using UsbSharp.Linux;

internal static class SessionCases
{
    internal static void Run()
    {
        var snapshot = new UsbfsDeviceInfo("/dev/null", "fixture", 0x34b7, 0x6877);
        byte[] device = [18, 1, 0, 2, 0, 0, 0, 64, 0xb7, 0x34, 0x77, 0x68, 0, 1, 0, 0, 0, 2];
        byte[] config = [9, 2, 18, 0, 1, 7, 0, 0x80, 50, 9, 4, 2, 0, 0, 0xff, 0, 0, 0];
        bool shortRead = false, busy = true;
        int claimed = 0, released = 0;
        int Read(SafeFileHandle fd, byte request, ushort value, Span<byte> buffer)
        {
            ReadOnlySpan<byte> bytes = (request, value) switch
            {
                (6, 0x0100) => device, (8, 0) => new byte[] { 7 },
                (6, 0x0200) => new byte[] { 9, 2, 9, 0, 0, 4, 0, 0x80, 50 },
                (6, 0x0201) => config, _ => throw new InvalidOperationException()
            };
            bytes[..buffer.Length].CopyTo(buffer);
            return buffer.Length - (shortRead && buffer.Length == 18 && value == 0x0201 ? 1 : 0);
        }
        void Interface(SafeFileHandle fd, bool claim, byte number)
        {
            if (number != 2) throw new InvalidOperationException("Not a descriptor interface number");
            if (busy) throw new UsbfsException("fixture", 16);
            if (claim) claimed++; else released++;
        }
        T Throws<T>(Action work) where T : Exception
        {
            try { work(); } catch (T expected) { return expected; }
            throw new Exception($"Expected {typeof(T).Name}");
        }
        var mismatch = UsbfsNative.Open(snapshot.Node);
        Throws<IOException>(() => UsbfsSession.OpenOwned(snapshot with { Vendor = 1 }, mismatch, Read, Interface));
        if (!mismatch.IsClosed) throw new Exception("open failure leaked fd");
        using var session = UsbfsSession.OpenOwned(snapshot, UsbfsNative.Open(snapshot.Node), Read, Interface);
        var active = session.ActiveConfiguration()!;
        if (active.ConfigurationValue != 7 || active.Interfaces.Single().InterfaceNumber != 2) throw new Exception("config value vs index");
        shortRead = true;
        Throws<InvalidDataException>(() => session.ActiveConfiguration());
        if (Throws<UsbfsException>(() => session.Claim(2)).Errno != 16) throw new Exception("Lost EBUSY");
        busy = false;
        session.Claim(2);
        Throws<InvalidOperationException>(() => session.Claim(2));
        session.Release(2);
        Throws<InvalidOperationException>(() => session.Release(2));
        session.Dispose();
        Throws<ObjectDisposedException>(() => session.Claim(2));
        if (claimed != 1 || released != 1) throw new Exception("Duplicate interface ioctl");
        Console.WriteLine("PASS injected controls: address reuse, config value != index, nonzero interface, short reply, busy/retry, claim lifetime");
    }
}
