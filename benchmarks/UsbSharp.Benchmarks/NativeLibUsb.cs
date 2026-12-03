using System.Runtime.InteropServices;

namespace UsbSharp.Benchmarks;

internal sealed class NativeLibUsb : IDisposable
{
    private const string Library = "libusb-1.0.dll";
    private readonly nint _context, _device;
    private readonly Thread _events;
    private volatile bool _stopping;
    private int _eventError;

    internal NativeLibUsb(string path, bool rawIo)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("找不到原生 libusb DLL。", path);
        nint module = NativeLibrary.Load(path);
        // 绑定本次命令指定的 DLL。模块随进程退出释放，P/Invoke 入口在此期间始终有效。
        NativeLibrary.SetDllImportResolver(typeof(NativeLibUsb).Assembly,
            (name, _, _) => name == Library ? module : 0);
        nint version = libusb_get_version();
        var versionText = $"{Marshal.ReadInt16(version)}.{Marshal.ReadInt16(version, 2)}.{Marshal.ReadInt16(version, 4)}";
        Check(libusb_init(out _context), "libusb_init");
        try
        {
            _device = OpenSingleBoard(_context);
            for (int i = 0; i < 3; i++) Check(libusb_claim_interface(_device, i), $"libusb_claim_interface({i})");
            Check(libusb_endpoint_set_raw_io(_device, 0x81, rawIo ? 1 : 0), "libusb_endpoint_set_raw_io(0x81)");
            _events = new Thread(Pump) { IsBackground = true, Name = "libusb events" };
            _events.Start();
            Version = versionText;
        }
        catch
        {
            if (_device != 0) libusb_close(_device);
            libusb_exit(_context);
            throw;
        }
    }

    private static unsafe nint OpenSingleBoard(nint context)
    {
        nint count = libusb_get_device_list(context, out nint list);
        if (count < 0) throw new IOException($"libusb_get_device_list 失败，libusb={count}。");
        try
        {
            nint match = SelectSingleBoard(new ReadOnlySpan<nint>((void*)list, checked((int)count)), IsBoard);
            Check(libusb_open(match, out nint handle), "libusb_open");
            return handle;
        }
        finally { libusb_free_device_list(list, 1); }
    }

    private static unsafe bool IsBoard(nint device)
    {
        byte* descriptor = stackalloc byte[18]; // libusb_device_descriptor 的 VID/PID 位于偏移 8 和 10。
        Check(libusb_get_device_descriptor(device, descriptor), "libusb_get_device_descriptor");
        return *(ushort*)(descriptor + 8) == 0x34b7 && *(ushort*)(descriptor + 10) == 0x6877;
    }

    internal static nint SelectSingleBoard(ReadOnlySpan<nint> devices, Func<nint, bool> isBoard)
    {
        nint match = 0;
        foreach (nint device in devices)
        {
            if (!isBoard(device)) continue;
            if (match != 0) throw new IOException("libusb 找到多台 USB2CANFD-S，请只连接一台测试板。");
            match = device;
        }
        return match != 0 ? match : throw new IOException("libusb 未找到 USB2CANFD-S。");
    }

    internal string Version { get; }
    internal Task<int> BulkAsync(byte endpoint, Memory<byte> buffer, CancellationToken token) =>
        new Request().RunAsync(_device, endpoint, buffer, token);

    private void Pump()
    {
        while (!_stopping)
        {
            var timeout = new Timeval { Microseconds = 100_000 };
            int status = libusb_handle_events_timeout_completed(_context, ref timeout, 0);
            if (status < 0 && status != -10)
            {
                Interlocked.CompareExchange(ref _eventError, status, 0);
                Thread.Sleep(10);
            }
        }
    }

    // 只有所有 BulkAsync 都已收尾后，外层才会调用 Dispose。
    public void Dispose()
    {
        _stopping = true;
        libusb_interrupt_event_handler(_context);
        _events.Join();
        libusb_close(_device);
        libusb_exit(_context);
        Check(_eventError, "libusb_handle_events_timeout_completed");
    }

    private static void Check(int code, string operation)
    {
        if (code < 0) throw new IOException($"{operation} 失败，libusb={code}。");
    }

    private sealed class Request
    {
        private readonly TaskCompletionSource<int> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        private nint _transfer;
        private CancellationToken _token;
        private bool _submitted;
        private static readonly Completion Callback = Complete;
        private static readonly nint CallbackPointer = Marshal.GetFunctionPointerForDelegate(Callback);

        internal async Task<int> RunAsync(nint device, byte endpoint, Memory<byte> buffer, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pin = buffer.Pin();
            _token = token;
            _transfer = libusb_alloc_transfer(0);
            if (_transfer == 0) throw new OutOfMemoryException("libusb_alloc_transfer");
            var self = default(GCHandle);
            try
            {
                self = GCHandle.Alloc(this);
                Fill(_transfer, device, endpoint, buffer.Length, pin, GCHandle.ToIntPtr(self));
                using var registration = token.UnsafeRegister(static state => ((Request)state!).Cancel(), this);
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    int submitted = libusb_submit_transfer(_transfer);
                    if (submitted < 0) Check(submitted, $"libusb_submit_transfer(0x{endpoint:X2})");
                    _submitted = true;
                }
                return await _result.Task.ConfigureAwait(false);
            }
            finally
            {
                // 注销取消回调后才能释放 transfer。已投递的请求始终等 libusb 回调。
                libusb_free_transfer(_transfer);
                if (self.IsAllocated) self.Free();
            }
        }

        private void Cancel()
        {
            lock (_gate)
            {
                // 即使 libusb 已先取走完成事件，仍由完成回调交付结果。
                if (_submitted) libusb_cancel_transfer(_transfer);
            }
        }

        private static unsafe void Fill(nint address, nint handle, byte endpoint, int length,
            System.Buffers.MemoryHandle pin, nint state)
        {
            var transfer = (Transfer*)address;
            transfer->Device = handle;
            transfer->Endpoint = endpoint;
            transfer->Type = 2; // LIBUSB_TRANSFER_TYPE_BULK
            transfer->Length = length;
            transfer->Callback = CallbackPointer;
            transfer->User = state;
            transfer->Buffer = (nint)pin.Pointer;
        }

        private static unsafe void Complete(nint address)
        {
            var transfer = (Transfer*)address;
            var request = (Request)GCHandle.FromIntPtr(transfer->User).Target!;
            lock (request._gate)
            {
                request._submitted = false;
                if (transfer->Status == 0) request._result.TrySetResult(transfer->ActualLength);
                else if (transfer->Status == 3 && request._token.IsCancellationRequested)
                    request._result.TrySetCanceled(request._token);
                else request._result.TrySetException(new IOException($"libusb 端点 0x{transfer->Endpoint:X2} 完成状态={transfer->Status}。"));
            }
        }
    }

    // 与 libusb.h 的公开结构一致，使用 Windows 的 LIBUSB_CALL (WINAPI)。
    [StructLayout(LayoutKind.Sequential)]
    private struct Transfer
    {
        internal nint Device;
        internal byte Flags, Endpoint, Type;
        internal uint Timeout;
        internal int Status, Length, ActualLength;
        internal nint Callback, User, Buffer;
        internal int NumIsoPackets;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeval { internal int Seconds, Microseconds; }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Completion(nint transfer);

    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_init(out nint ctx);
    [DllImport(Library, ExactSpelling = true)] private static extern void libusb_exit(nint ctx);
    [DllImport(Library, ExactSpelling = true)] private static extern nint libusb_get_version();
    [DllImport(Library, ExactSpelling = true)] private static extern nint libusb_get_device_list(nint ctx, out nint list);
    [DllImport(Library, ExactSpelling = true)] private static extern void libusb_free_device_list(nint list, int unref);
    [DllImport(Library, ExactSpelling = true)] private static extern unsafe int libusb_get_device_descriptor(nint device, byte* descriptor);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_open(nint device, out nint handle);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_claim_interface(nint dev, int number);
    [DllImport(Library, ExactSpelling = true)] private static extern void libusb_close(nint dev);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_endpoint_set_raw_io(nint dev, byte endpoint, int enable);
    [DllImport(Library, ExactSpelling = true)] private static extern nint libusb_alloc_transfer(int isoPackets);
    [DllImport(Library, ExactSpelling = true)] private static extern void libusb_free_transfer(nint transfer);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_submit_transfer(nint transfer);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_cancel_transfer(nint transfer);
    [DllImport(Library, ExactSpelling = true)] private static extern int libusb_handle_events_timeout_completed(nint ctx, ref Timeval timeout, nint completed);
    [DllImport(Library, ExactSpelling = true)] private static extern void libusb_interrupt_event_handler(nint ctx);
}
