using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace UsbSharp.Transfers;

/// <summary>把普通异步管道 I/O 的完成包交给 Windows 线程池。</summary>
internal sealed unsafe class PipeCompletionPort : IDisposable
{
    // Native callbacks provide an OVERLAPPED address but no device context. Hold each
    // registered request until its packet arrives, and ignore foreign packet addresses.
    private static readonly Dictionary<nint, OverlappedRequest> Requests = new();
    private static readonly NativeIoCallback Callback = OnCompletion;
    private bool _closed;

    private readonly Action<IThreadPoolWorkItem>? _dispatchCancellation;

    internal void QueueCancellation(IThreadPoolWorkItem item)
    {
        if (_dispatchCancellation is { } dispatch) dispatch(item);
        else ThreadPool.UnsafeQueueUserWorkItem(item, preferLocal: false);
    }

    internal PipeCompletionPort(SafeFileHandle file, Action<IThreadPoolWorkItem>? dispatchCancellation = null)
    {
        _dispatchCancellation = dispatchCancellation;
        if (!BindIoCompletionCallback(file, Callback, 0))
            throw new UsbException("BindIoCompletionCallback", Marshal.GetLastPInvokeError());
    }

    internal void Attach(NativeOverlapped* address, OverlappedRequest request)
    {
        lock (Requests)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            Requests.Add((nint)address, request);
        }
    }

    internal void Detach(NativeOverlapped* address)
    {
        lock (Requests) Requests.Remove((nint)address);
    }

    private static void OnCompletion(uint error, uint bytes, nint address)
    {
        OverlappedRequest? request;
        lock (Requests) Requests.Remove(address, out request);
        request?.OnPortPacket(error == 0, bytes);
    }

    public void Dispose()
    {
        // The device closes the associated file after all accepted requests drain.
        lock (Requests) _closed = true;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void NativeIoCallback(uint error, uint bytes, nint address);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool BindIoCompletionCallback(SafeFileHandle file, NativeIoCallback callback, uint flags);
}
