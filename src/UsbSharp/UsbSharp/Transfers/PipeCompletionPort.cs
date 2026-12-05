using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbSharp.Transfers;

// Ordinary asynchronous pipes only. The device keeps the port alive through its drain.
internal sealed unsafe class PipeCompletionPort : IDisposable
{
    private readonly SafeFileHandle? _port;
    private readonly Thread? _worker;
    private static readonly Dictionary<nint, OverlappedRequest> SystemRequests = new();
    private static readonly NativeIoCallback SystemCallback = OnSystemCompletion;
    internal bool SystemWorkers { get; }

    private readonly Dictionary<nint, OverlappedRequest> _requests = new();
    private readonly bool _packetLengths;
    private bool _closed;
    private readonly RequestStorage? _storage;

    // The optional pinned slab is retained by every outstanding request through its port.
    // Overflow uses the normal allocator. There is no concurrency limit on public I/O.
    private sealed class RequestStorage
    {
        private const int Capacity = 16;
        private static readonly int Stride = sizeof(NativeOverlapped) + sizeof(nint);
        private readonly byte[] _memory = GC.AllocateArray<byte>(Capacity * Stride, pinned: true);
        private readonly OverlappedRequest?[] _owners = new OverlappedRequest?[Capacity];
        private readonly nint _start;

        internal RequestStorage()
        {
            fixed (byte* data = _memory) _start = (nint)data;
        }

        internal NativeOverlapped* Rent(OverlappedRequest owner)
        {
            for (int i = 0; i < _owners.Length; i++)
            {
                if (Volatile.Read(ref _owners[i]) is not null ||
                    Interlocked.CompareExchange(ref _owners[i], owner, null) is not null) continue;
                var ov = (NativeOverlapped*)(_start + i * Stride);
                *ov = default;
                return ov;
            }
            return null;
        }

        internal int Index(nint address)
        {
            nuint offset = (nuint)(address - _start);
            if (offset >= (nuint)_memory.Length || offset % (nuint)Stride != 0) return -1;
            return (int)(offset / (nuint)Stride);
        }

        internal OverlappedRequest? Owner(int slot) => Volatile.Read(ref _owners[slot]);
        internal void Return(int slot) => Volatile.Write(ref _owners[slot], null);
    }

    internal NativeOverlapped* RentStorage(OverlappedRequest owner) => _storage is null ? null : _storage.Rent(owner);

    internal bool ReturnStorage(NativeOverlapped* address)
    {
        int slot = _storage?.Index((nint)address) ?? -1;
        if (slot < 0) return false;
        _storage!.Return(slot);
        return true;
    }

    internal PipeCompletionPort(SafeFileHandle file, bool packetLengths, bool reuseStorage, bool systemWorkers)
    {
        SystemWorkers = systemWorkers;
        if (systemWorkers)
        {
            if (!packetLengths || reuseStorage) throw new ArgumentException("System callbacks use registered packet addresses.");
            _requests = SystemRequests;
            if (!BindIoCompletionCallback(file, SystemCallback, 0))
                throw new UsbException("BindIoCompletionCallback", Marshal.GetLastPInvokeError());
            return;
        }
        _packetLengths = packetLengths;
        if (reuseStorage) _storage = new RequestStorage();
        _port = CreateIoCompletionPort(file, 0, 1, 1);
        if (_port.IsInvalid) throw new UsbException("CreateIoCompletionPort", Marshal.GetLastPInvokeError());
        _worker = new Thread(Run) { IsBackground = true, Name = "UsbSharp pipe IOCP" };
        try { _worker.UnsafeStart(); }
        catch { _port.Dispose(); throw; }
    }

    private static void OnSystemCompletion(uint error, uint bytes, nint address)
    {
        // The Windows pool invokes this on a non-I/O worker. A blocked continuation
        // must never occupy the sole device pump or retain a device/request lock.
        OverlappedRequest? request;
        lock (SystemRequests) SystemRequests.Remove(address, out request);
        request?.OnPortPacket(error == 0, bytes);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeIoCallback(uint error, uint bytes, nint address);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool BindIoCompletionCallback(SafeFileHandle file, NativeIoCallback callback, uint flags);

    internal void Attach(NativeOverlapped* address, OverlappedRequest request)
    {
        if (_storage?.Index((nint)address) >= 0)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
            return;
        }
        lock (_requests)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            _requests.Add((nint)address, request);
        }
    }

    internal void Detach(NativeOverlapped* address)
    {
        if (_storage?.Index((nint)address) >= 0) return;
        lock (_requests) _requests.Remove((nint)address);
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                // A failed I/O also dequeues a packet. WinUSB supplies its error and partial bytes.
                bool ok = GetQueuedCompletionStatus(_port!, out uint bytes, out nuint key, out nint address, uint.MaxValue);
                if (address == 0)
                {
                    if (ok && key == 0) return;
                    continue;
                }
                OverlappedRequest? request;
                int slot = _storage?.Index(address) ?? -1;
                if (slot >= 0) request = _storage!.Owner(slot);
                else lock (_requests) _requests.Remove(address, out request);
                request?.OnPortPacket(ok && _packetLengths, bytes);
            }
        }
        finally { _port!.Dispose(); }
    }

    public void Dispose()
    {
        lock (_requests)
        {
            if (_closed) return;
            Volatile.Write(ref _closed, true);
            if (SystemWorkers) return;
            if (!PostQueuedCompletionStatus(_port!, 0, 0, 0))
                throw new UsbException("PostQueuedCompletionStatus", Marshal.GetLastPInvokeError());
        }
        if (Thread.CurrentThread != _worker) _worker!.Join();
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateIoCompletionPort(SafeFileHandle file, nint existing, nuint key, uint concurrency);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint count, out nuint key, out nint address, uint timeout);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostQueuedCompletionStatus(SafeFileHandle port, uint count, nuint key, nint address);
}
