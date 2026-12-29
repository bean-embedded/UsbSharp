using UsbSharp;
using Microsoft.Win32.SafeHandles;
using UsbSharp.Linux;

internal static class SessionCases
{
    internal static void Run()
    {
        var snapshot = new UsbfsDeviceInfo("/dev/null", "fixture", 0x34b7, 0x6877);
        byte[] device = [18, 1, 0, 2, 0, 0, 0, 64, 0xb7, 0x34, 0x77, 0x68, 0, 1, 0, 0, 0, 2];
        byte[] config = [9, 2, 32, 0, 1, 7, 0, 0x80, 50, 9, 4, 2, 0, 2, 0xff, 0, 0, 0,
                         7, 5, 0x85, 3, 16, 0, 4, 7, 5, 0x03, 3, 16, 0, 4];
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
            return buffer.Length - (shortRead && buffer.Length == config.Length && value == 0x0201 ? 1 : 0);
        }
        void Interface(SafeFileHandle fd, bool claim, byte number)
        {
            if (number != 2) throw new InvalidOperationException("Not a descriptor interface number");
            if (busy) throw UsbException.LinuxError("fixture", 16);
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
        if (Throws<UsbException>(() => session.Claim(2)).NativeErrorCode != 16) throw new Exception("Lost EBUSY");
        busy = false;
        session.Claim(2);
        Throws<InvalidOperationException>(() => session.Claim(2));
        shortRead = false;
        var first = session.LoadEndpoints(2);
        var second = session.LoadEndpoints(2);
        using var custom = new ProbeBuffer(16);
        var slot = new UsbfsResultSlot();
        Throws<NotSupportedException>(() => session.TransferReceipt(slot, 2, first[0], custom.Slice, default));
        custom.Check(0);
        Throws<InvalidOperationException>(() => session.TransferReceipt(slot, 2, first[0], new byte[16], default));
        Throws<ArgumentException>(() => session.TransferReceipt(slot, 2, first[0] with { }, new byte[16], default));
        // The last endpoint in this snapshot is valid, but an equal record
        // constructed outside the snapshot must never be accepted.
        Throws<ArgumentException>(() => session.TransferAsync(2, second[^1] with { }, []));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        // A pre-canceled transfer validates the endpoint without touching /dev/null.
        if (!session.TransferAsync(2, first[0], new byte[16], token: stop.Token).IsCanceled ||
            !session.TransferAsync(2, second[1], new byte[16], token: stop.Token).IsCanceled)
            throw new Exception("Repeated discovery invalidated an active endpoint");
        config[24] = 8; // change bInterval but keep the address and setting
        var changed = session.LoadEndpoints(2);
        if (changed[0].Interval != 8) throw new Exception("Stale interval");
        Throws<ArgumentException>(() => session.TransferAsync(2, first[0], [], token: stop.Token));
        shortRead = true;
        Throws<InvalidDataException>(() => session.LoadEndpoints(2));
        Throws<ArgumentException>(() => session.TransferAsync(2, changed[0], [], token: stop.Token));
        shortRead = false;
        var old = session.LoadEndpoints(2);
        session.Release(2);
        Throws<InvalidOperationException>(() => session.Release(2));
        session.Claim(2);
        session.LoadEndpoints(2);
        Throws<ArgumentException>(() => session.TransferAsync(2, old[0], [], token: stop.Token));
        session.Release(2);
        shortRead = true;
        Throws<InvalidDataException>(() => session.ClaimView(2));
        if (claimed != 3 || released != 3) throw new Exception("Failed claim was not rolled back");
        shortRead = false;
        var view = session.ClaimView(2);
        if (!ReferenceEquals(view, session.ClaimView(2)) || view.QueryActiveEndpoints().Count != 2)
            throw new Exception("Claim retry or duplicate claim failed");
        session.Release(2);
        session.Dispose();
        Throws<ObjectDisposedException>(() => session.Claim(2));
        Throws<ObjectDisposedException>(() => session.ClaimView(2));
        if (claimed != 4 || released != 4) throw new Exception("Duplicate interface ioctl");
        Console.WriteLine("PASS injected controls: address reuse, config value != index, nonzero interface, short reply, busy/retry, repeated lookup, changed descriptor, claim lifetime");
    }
}
