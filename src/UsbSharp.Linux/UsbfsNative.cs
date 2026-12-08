using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbSharp.Linux;

internal sealed class UsbfsException(string operation, int errno) : IOException($"{operation}: errno {errno} ({Marshal.GetPInvokeErrorMessage(errno)})")
{
    internal int Errno { get; } = errno;
}

// Isolate the synchronous UAPI used in L1. The C probe verifies these x86-64 request numbers and layouts.
[StructLayout(LayoutKind.Sequential)]
internal struct ControlTransfer
{
    internal byte Type, Request;
    internal ushort Value, Index, Length;
    internal uint Timeout;
    internal nint Data;
}

internal static partial class UsbfsNative
{
    internal const uint Control = 0xc0185500, Claim = 0x8004550f, Release = 0x80045510;
    internal const int OpenFlags = 2 | 0x80000; // O_RDWR | O_CLOEXEC

    [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int OpenFd(string path, int flags);
    // ioctl is variadic in libc; these fixed signatures are for the Linux x86-64 ABI only.
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int ControlIoctl(SafeFileHandle fd, nuint request, ref ControlTransfer arg);
    [LibraryImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static partial int InterfaceIoctl(SafeFileHandle fd, nuint request, ref uint arg);

    internal static SafeFileHandle Open(string path)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("L1 is validated only on Linux x86-64.");
        int fd = OpenFd(path, OpenFlags);
        if (fd < 0) throw new UsbfsException("open " + path, Marshal.GetLastPInvokeError());
        return new SafeFileHandle(fd, ownsHandle: true);
    }

    internal static unsafe int ReadControl(SafeFileHandle fd, byte request, ushort value, Span<byte> buffer)
    {
        fixed (byte* ptr = buffer)
        {
            var setup = new ControlTransfer { Type = 0x80, Request = request, Value = value, Length = checked((ushort)buffer.Length), Timeout = 1000, Data = (nint)ptr };
            int count = ControlIoctl(fd, Control, ref setup);
            if (count < 0) throw new UsbfsException($"USBDEVFS_CONTROL request {request}", Marshal.GetLastPInvokeError());
            return count;
        }
    }

    internal static void Interface(SafeFileHandle fd, bool claim, byte number)
    {
        uint arg = number;
        if (InterfaceIoctl(fd, claim ? Claim : Release, ref arg) < 0)
            throw new UsbfsException(claim ? "USBDEVFS_CLAIMINTERFACE" : "USBDEVFS_RELEASEINTERFACE", Marshal.GetLastPInvokeError());
    }
}
