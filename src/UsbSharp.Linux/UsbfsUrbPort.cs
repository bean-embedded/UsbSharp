using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbSharp.Linux;

[StructLayout(LayoutKind.Sequential)]
internal struct UsbfsUrb
{
    internal byte Type, Endpoint;
    internal int Status;
    internal uint Flags;
    internal nint Buffer;
    internal int BufferLength, ActualLength, StartFrame, PacketCount, ErrorCount;
    internal uint Signal;
    internal nint UserContext;
}

[StructLayout(LayoutKind.Sequential)]
internal struct UsbfsPollFd
{
    internal int Fd;
    internal short Events, Returned;
}

// One owner polls, discards, reaps, switches and closes. In the direct experiment
// a caller can submit while the owner polls or reaps. Wake can run concurrently.
internal interface IUsbfsUrbPort : IDisposable
{
    void Submit(nint address);
    void Discard(nint address);
    nint Reap();
    bool Wait(int milliseconds);
    void Wake();
    void CloseDevice();
}

internal sealed unsafe partial class UsbfsUrbPort : IUsbfsUrbPort
{
    internal const uint SubmitUrb = 0x8038550a, DiscardUrb = 0x550b, ReapUrb = 0x4008550d, GetCapabilities = 0x8004551a;
    internal const byte BulkType = 3, InterruptType = 1, ControlType = 2;
    internal const uint ReapAfterDisconnect = 0x10;
    internal const int EventFlags = 0x80800; // EFD_CLOEXEC | EFD_NONBLOCK
    internal const short In = 0x001, Out = 0x004, Err = 0x008, Hup = 0x010, Invalid = 0x020;
    private const int Interrupted = 4, Again = 11;
    private readonly SafeFileHandle device, signal;

    internal UsbfsUrbPort(SafeFileHandle device)
    {
        uint caps = 0;
        Call(device, GetCapabilities, (nint)(&caps), "USBDEVFS_GET_CAPABILITIES");
        if ((caps & ReapAfterDisconnect) == 0) throw new NotSupportedException("usbfs cannot reap URBs after disconnect.");
        int fd = EventFd(0, EventFlags);
        if (fd < 0) throw UsbException.LinuxError("eventfd", Marshal.GetLastPInvokeError());
        this.device = device;
        signal = new(fd, ownsHandle: true);
    }

    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int Ioctl(SafeFileHandle fd, nuint command, nint arg);
    [LibraryImport("libc", EntryPoint = "eventfd", SetLastError = true)]
    private static partial int EventFd(uint initial, int flags);
    [LibraryImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static partial int Poll(UsbfsPollFd* fds, nuint count, int timeout);
    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(SafeFileHandle fd, ulong* value, nuint length);
    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(SafeFileHandle fd, ulong* value, nuint length);

    private static void Call(SafeFileHandle fd, uint command, nint arg, string operation)
    {
        while (Ioctl(fd, command, arg) < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error != Interrupted) throw UsbException.LinuxError(operation, error);
        }
    }

    public void Submit(nint address) => Call(device, SubmitUrb, address, "USBDEVFS_SUBMITURB");
    public void Discard(nint address) => Call(device, DiscardUrb, address, "USBDEVFS_DISCARDURB");

    public nint Reap()
    {
        nint completed = 0;
        while (Ioctl(device, ReapUrb, (nint)(&completed)) < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == Again) return 0;
            if (error != Interrupted) throw UsbException.LinuxError("USBDEVFS_REAPURBNDELAY", error);
        }
        if (completed == 0) throw new InvalidDataException("usbfs returned a null completed URB.");
        return completed;
    }

    public bool Wait(int milliseconds)
    {
        UsbfsPollFd* fds = stackalloc UsbfsPollFd[2];
        fds[0] = new() { Fd = (int)device.DangerousGetHandle(), Events = Out };
        fds[1] = new() { Fd = (int)signal.DangerousGetHandle(), Events = In };
        if (Poll(fds, 2, milliseconds) < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == Interrupted) return false; // owner recomputes the remaining time
            throw UsbException.LinuxError("poll", error);
        }
        if ((fds[1].Returned & (Err | Hup | Invalid)) != 0) throw new IOException("usbfs eventfd is no longer usable.");
        if ((fds[1].Returned & In) != 0)
        {
            ulong ignored;
            while (Read(signal, &ignored, 8) < 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == Again) break;
                if (error != Interrupted) throw UsbException.LinuxError("eventfd read", error);
            }
        }
        return (fds[0].Returned & (Hup | Err | Invalid)) != 0;
    }

    public void Wake()
    {
        ulong one = 1;
        while (Write(signal, &one, 8) < 0)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == Again) return; // already signaled
            if (error != Interrupted) throw UsbException.LinuxError("eventfd write", error);
        }
    }

    public void CloseDevice() => device.Dispose();
    public void Dispose() => signal.Dispose();
}
