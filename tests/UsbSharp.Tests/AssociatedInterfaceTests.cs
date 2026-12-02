using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static unsafe class AssociatedInterfaceTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Associated: 并发获取同一索引复用一个句柄和视图", Cache),
        ("Associated: 缺失索引和空句柄保留错误且不转移所有权", AcquireFailure),
        ("Associated: 描述符失败后复用已获得的句柄重试", RetryDescriptor),
        ("Associated: 端点使用所属接口的描述符和管道", EndpointMetadata),
        ("Associated: 同步读写和超时策略使用关联句柄", PipeOperations),
        ("Associated: 关联端点不可跨会话使用", SessionBoundary),
        ("Associated: 在途请求用关联句柄投递、初始句柄收尾后再释放", PendingTransfer),
        ("Associated: 释放一个接口失败仍释放其余接口和文件", FreeFailure),
    ];

    private static void Cache()
    {
        using var session = new Session();
        var views = new UsbInterface[16];
        Parallel.For(0, views.Length, i => views[i] = session.Get(0));
        Check.True(views.All(view => ReferenceEquals(view, views[0])));
        Check.Equal((byte)0, views[0].AssociatedIndex);
        Check.Equal((byte)7, views[0].InterfaceNumber);
        Check.Equal((byte)8, session.Get(1).InterfaceNumber);
        Check.Equal(2, session.AcquireCalls);
        Check.Equal(2, session.DescriptorCalls);
    }

    private static void AcquireFailure()
    {
        using var session = new Session();
        var error = Check.Throws<UsbException>(() => session.Device.GetAssociatedInterfaceCore(255,
            (nint initial, byte index, out nint handle) =>
            {
                Check.Equal((byte)255, index);
                handle = 777; // 失败时输出参数没有所有权。
                Marshal.SetLastPInvokeError(259);
                return false;
            }, session.Describe));
        Check.Equal("WinUsb_GetAssociatedInterface", error.Operation);
        Check.Equal(259, error.NativeErrorCode);
        Check.Throws<InvalidDataException>(() => session.Device.GetAssociatedInterfaceCore(0,
            (nint initial, byte index, out nint handle) => { handle = 0; return true; }, session.Describe));
        Check.Equal(0, session.DescriptorCalls);
        session.Device.Dispose();
        Check.True(session.Freed.SequenceEqual(new nint[] { Session.Initial }));
    }

    private static void RetryDescriptor()
    {
        using var session = new Session { DescriptorError = 31 };
        var error = Check.Throws<UsbException>(() => session.Get(0));
        Check.Equal("WinUsb_QueryInterfaceSettings", error.Operation);
        Check.Equal(31, error.NativeErrorCode);
        // 即使该索引的视图尚未创建，会话也必须记住并释放它的句柄。
        Check.Throws<UsbException>(() => session.Get(1));
        session.DescriptorError = 0;
        Check.Equal((byte)7, session.Get(0).InterfaceNumber);
        Check.Equal(2, session.AcquireCalls);
        Check.Equal(3, session.DescriptorCalls);
        session.Device.Dispose();
        session.CheckClosed(2);
    }

    private static void EndpointMetadata()
    {
        using var session = new Session();
        UsbInterface view = session.Get(1);
        var endpoints = view.QueryEndpointsCore(2, session.Describe, session.Pipe);
        Check.Equal(2, endpoints.Count);
        Check.Equal(Session.Associated(1), session.LastDescriptorHandle);
        Check.Equal(Session.Associated(1), session.LastPipeHandle);
        Check.Equal((byte)2, session.LastSettingIndex);
        Check.Equal((byte?)1, endpoints[0].AssociatedInterfaceIndex);
        Check.Equal((byte)8, endpoints[0].InterfaceNumber);
        Check.Equal((byte)4, endpoints[0].AlternateSetting);
        Check.Equal((byte)2, endpoints[0].AlternateSettingIndex);
        var initial = session.Device.QueryEndpointsCore(0, session.Describe, session.Pipe);
        Check.True(initial[0].AssociatedInterfaceIndex is null);
        Check.Equal(Session.Initial, session.LastPipeHandle);
        session.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => view.QueryEndpoints());
        Check.Throws<ObjectDisposedException>(() => session.Device.GetAssociatedInterface(1));
        Check.Equal((byte)8, view.InterfaceNumber);
    }

    private static void PipeOperations()
    {
        using var session = new Session();
        foreach (byte index in new byte[] { 0, 1 })
        {
            var endpoints = session.Get(index).QueryEndpointsCore(2, session.Describe, session.Pipe);
            nint expected = Session.Associated(index);
            bool Current(nint handle, out byte setting)
            {
                Check.Equal(expected, handle);
                setting = 4;
                return true;
            }
            bool Transfer(nint handle, byte pipe, byte* data, uint length, uint* count, NativeOverlapped* ov)
            {
                Check.Equal(expected, handle);
                Check.True(ov == null);
                *count = length;
                return true;
            }
            Check.Equal(1, session.Device.ReadCore(endpoints[0], new byte[1], Current, Transfer));
            Check.Equal(2, session.Device.WriteCore(endpoints[1], new byte[2], Current, Transfer));
            session.Device.SetPipeTimeoutCore(endpoints[1], 42, Current, (handle, pipe, policy, length, data) =>
            {
                Check.Equal(expected, handle);
                Check.Equal(42u, *(uint*)data);
                return true;
            });
            uint timeout = session.Device.GetPipeTimeoutCore(endpoints[0], Current,
                (nint handle, byte pipe, uint policy, ref uint length, void* data) =>
                {
                    Check.Equal(expected, handle);
                    *(uint*)data = 17;
                    return true;
                });
            Check.Equal(17u, timeout);
        }
    }

    private static void SessionBoundary()
    {
        using var a = new Session();
        using var b = new Session();
        UsbEndpoint foreign = a.Get(0).QueryEndpointsCore(2, a.Describe, a.Pipe)[0];
        b.Get(0);
        Check.Throws<ArgumentException>(() => b.Device.Read(foreign, new byte[1]));
        Check.Throws<ArgumentException>(() => b.Device.GetPipeTimeoutMilliseconds(foreign));
    }

    private static void PendingTransfer()
    {
        using var session = new Session();
        UsbEndpoint input = session.Get(1).QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        nint eventHandle = 0, submitted = 0, queried = 0;
        Task<int> transfer = session.Device.TransferAsyncCore(input, new byte[4], true,
            (nint handle, out byte setting) => { setting = 4; return true; },
            (handle, pipe, data, length, count, ov) =>
            {
                submitted = handle;
                eventHandle = ov->EventHandle & ~(nint)1;
                Marshal.SetLastPInvokeError(997);
                return false;
            },
            (nint handle, NativeOverlapped* ov, out uint count) => { queried = handle; count = 2; return true; });
        try
        {
            Check.True(!transfer.IsCompleted);
            Task close = session.Device.DisposeAsync().AsTask();
            Check.True(!close.IsCompleted && session.Freed.Count == 0 && !session.File.IsClosed);
            Check.Equal(Session.Associated(1), submitted);
        }
        finally { Check.True(Kernel32Native.SetEvent(eventHandle)); }
        Check.Equal(2, transfer.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
        Check.Equal(Session.Initial, queried);
        session.Device.Dispose();
        session.CheckClosed(1, 1);
    }

    private static void FreeFailure()
    {
        using var session = new Session();
        session.Get(0);
        session.Get(1);
        session.ThrowOnFree = Session.Associated(0);
        Check.Throws<InvalidOperationException>(session.Device.Dispose);
        Check.Throws<InvalidOperationException>(session.Device.Dispose);
        session.CheckClosed(2);
    }

    private sealed class Session : IDisposable
    {
        internal const int Initial = 400;
        internal readonly SafeFileHandle File = new(123, ownsHandle: false);
        internal readonly List<nint> Freed = [];
        internal readonly UsbDevice Device;
        internal int AcquireCalls, DescriptorCalls, DescriptorError;
        internal nint LastDescriptorHandle, LastPipeHandle, ThrowOnFree;
        internal byte LastSettingIndex;

        internal Session()
        {
            Device = UsbDevice.OpenCore("associated-test", _ => File,
                (SafeFileHandle file, out nint handle) => { handle = Initial; return true; },
                handle =>
                {
                    Check.True(!File.IsClosed);
                    Freed.Add(handle);
                    if (handle == ThrowOnFree) throw new InvalidOperationException("模拟释放失败。");
                    return true;
                }, file => true);
        }

        internal static nint Associated(byte index) => 500 + index;
        internal UsbInterface Get(byte index) => Device.GetAssociatedInterfaceCore(index,
            (nint initial, byte i, out nint handle) =>
            {
                Check.Equal((nint)Initial, initial);
                AcquireCalls++;
                handle = Associated(i);
                return true;
            }, Describe);

        internal bool Describe(nint handle, byte index, out UsbInterfaceDescriptor descriptor)
        {
            DescriptorCalls++;
            LastDescriptorHandle = handle;
            LastSettingIndex = index;
            descriptor = new() { InterfaceNumber = handle == Initial ? (byte)3 : (byte)(handle - 500 + 7),
                AlternateSetting = index == 2 ? (byte)4 : (byte)0, NumEndpoints = 2 };
            Marshal.SetLastPInvokeError(DescriptorError);
            return DescriptorError == 0;
        }

        internal bool Pipe(nint handle, byte setting, byte index, out WinUsbPipeInformation info)
        {
            LastPipeHandle = handle;
            Check.Equal(LastSettingIndex, setting);
            info = new() { PipeType = UsbPipeType.Bulk, PipeId = index == 0 ? (byte)0x81 : (byte)2 };
            return true;
        }

        internal void CheckClosed(int count, byte startIndex = 0)
        {
            Check.True(File.IsClosed);
            Check.Equal(count + 1, Freed.Count);
            Check.Equal((nint)Initial, Freed[^1]);
            for (int i = 0; i < count; i++)
                Check.True(Freed.Take(count).Contains(Associated((byte)(startIndex + i))));
        }

        public void Dispose() { if (!File.IsClosed) Device.Dispose(); }
    }
}
