using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static unsafe class AssociatedInterfaceTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Recovery: 原传输错误可见，恢复后新传输成功", TransferAfterStall),
        ("Recovery: 管道传输中拒绝改布尔策略，其他管道仍可设置", BusyPolicy),
        ("Recovery: 管道排空后 Reset 并按需 Flush，其他管道可继续", RecoveryOrder),
        ("Recovery: 单独中止只等待指定管道", AbortOnly),
        ("Recovery: 各原生步骤失败保留错误，显式重试后恢复", RetryRecovery),
        ("Recovery: 关闭等正在执行的 Reset 返回并跳过后续 Flush", CloseDuringReset),
        ("Settings: 切换使用设置值并使切回前的端点快照失效", Generations),
        ("Settings: 排空目标接口所有管道且其他接口可继续投递", DrainInterface),
        ("Settings: 中止失败后仍收尾并保留首个原生错误", AbortFailure),
        ("Settings: 设置失败后重新查询并核对驱动实际状态", SetFailure),
        ("Settings: 排空期间关闭设备会跳过设置调用", CloseDuringDrain),
        ("Settings: 正在执行的设置调用保持句柄有效", CloseDuringSet),
        ("Settings: 标准 SET_INTERFACE 控制请求同步切换并使旧端点失效", RawSetInterface),
        ("Associated: 并发获取同一索引复用一个句柄和视图", Cache),
        ("Associated: 缺失索引和空句柄保留错误且不转移所有权", AcquireFailure),
        ("Associated: 描述符失败后复用已获得的句柄重试", RetryDescriptor),
        ("Associated: 端点使用所属接口的描述符和管道", EndpointMetadata),
        ("Associated: 同步读写和超时策略使用关联句柄", PipeOperations),
        ("Associated: 关联端点不可跨会话使用", SessionBoundary),
        ("Associated: 在途请求用关联句柄投递、初始句柄收尾后再释放", PendingTransfer),
        ("Associated: 释放一个接口失败仍释放其余接口和文件", FreeFailure),
    ];

    private static void TransferAfterStall()
    {
        using var session = new Session();
        var input = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        using var failed = new Pending(session, input);
        failed.Complete(31); // 模拟驱动向应用报告失败，31 本身不能诊断为 STALL。
        Finish(session.Device.MaintainPipeCore(input, true, false, Current, UnexpectedAbort, (_, _) => true, UnexpectedAbort));
        Check.True(failed.Transfer.IsFaulted);
        using var next = new Pending(session, input);
        next.Complete(0);
        Check.Equal(1, next.Transfer.Result);
    }

    private static void BusyPolicy()
    {
        using var session = new Session();
        var endpoints = session.Get(1).QueryEndpointsCore(2, session.Describe, session.Pipe);
        using var pending = new Pending(session, endpoints[0]);
        Check.Throws<InvalidOperationException>(() => session.Device.SetBooleanPolicyCore(endpoints[0],
            UsbBooleanPipePolicy.RawIo, true, Current, (_, _, _, _, _) => throw new Exception()));
        session.Device.SetBooleanPolicyCore(endpoints[1], UsbBooleanPipePolicy.ShortPacketTerminate, true, Current,
            (handle, pipe, _, _, _) => { Check.Equal(Session.Associated(1), handle); Check.Equal((byte)2, pipe); return true; });
        pending.Complete(0);
    }

    private static void RecoveryOrder()
    {
        using var session = new Session();
        var endpoints = session.Get(1).QueryEndpointsCore(2, session.Describe, session.Pipe);
        UsbEndpoint input = endpoints[0], output = endpoints[1];
        using var first = new Pending(session, input);
        using var second = new Pending(session, input);
        using var aborted = new ManualResetEventSlim();
        var calls = new List<string>();
        bool Record(nint h, byte p, string op)
        {
            Check.Equal(Session.Associated(1), h);
            Check.Equal(input.PipeId, p);
            calls.Add(op);
            return true;
        }
        Task maintenance = session.Device.MaintainPipeCore(input, true, true, Current,
            (h, p) => { Record(h, p, "abort"); aborted.Set(); return true; },
            (h, p) => Record(h, p, "reset"), (h, p) => Record(h, p, "flush"));
        try
        {
            Check.True(aborted.Wait(TimeSpan.FromSeconds(5)));
            Check.Throws<InvalidOperationException>(() => session.Device.Read(input, new byte[1]));
            Check.Throws<InvalidOperationException>(() => Finish(session.Device.AbortPipeAsync(input)));
            Check.Throws<InvalidOperationException>(() => Finish(session.Get(1).SetAlternateSettingAsync(1)));
            using var unrelated = new Pending(session, output);
            first.Complete(995);
            Check.True(calls.SequenceEqual(new[] { "abort" }));
            Check.True(!maintenance.IsCompleted && !unrelated.Transfer.IsCompleted);
            second.Complete(0);
            Finish(maintenance);
            Check.True(!unrelated.Transfer.IsCompleted);
            unrelated.Complete(0);
        }
        finally { first.Dispose(); second.Dispose(); Finish(maintenance); }
        Check.True(calls.SequenceEqual(new[] { "abort", "reset", "flush" }));
        using var next = new Pending(session, input);
        next.Complete(0);
    }

    private static bool Current(nint handle, out byte value) { value = 4; return true; }

    private static void AbortOnly()
    {
        using var session = new Session();
        var endpoints = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe);
        Check.Throws<ArgumentException>(() => Finish(session.Device.RecoverPipeAsync(endpoints[1], flushBufferedInput: true)));
        using var pending = new Pending(session, endpoints[1]);
        using var aborted = new ManualResetEventSlim();
        Task action = session.Device.MaintainPipeCore(endpoints[1], false, false, Current,
            (h, p) => { aborted.Set(); return true; }, UnexpectedAbort, UnexpectedAbort);
        Check.True(aborted.Wait(TimeSpan.FromSeconds(5)));
        Check.True(!action.IsCompleted);
        pending.Complete(995);
        Finish(action);
        // 空闲管道无需中止；默认恢复只做 Reset。
        int resets = 0;
        Finish(session.Device.MaintainPipeCore(endpoints[1], true, false, Current, UnexpectedAbort,
            (h, p) => { resets++; return true; }, UnexpectedAbort));
        Check.Equal(1, resets);
    }

    private static void RetryRecovery()
    {
        foreach (string operation in new[] { "WinUsb_AbortPipe", "WinUsb_ResetPipe", "WinUsb_FlushPipe" })
        {
            using var session = new Session();
            var input = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
            using var pending = new Pending(session, input);
            using var aborted = new ManualResetEventSlim();
            var calls = new List<string>();
            bool Step(string name)
            {
                calls.Add(name);
                if (name == "WinUsb_AbortPipe") aborted.Set();
                if (name != operation) return true;
                Marshal.SetLastPInvokeError(31);
                return false;
            }
            Task recovery = session.Device.MaintainPipeCore(input, true, true, Current,
                (h, p) => Step("WinUsb_AbortPipe"), (h, p) => Step("WinUsb_ResetPipe"), (h, p) => Step("WinUsb_FlushPipe"));
            Check.True(aborted.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!recovery.IsCompleted);
            pending.Complete(995);
            var error = Check.Throws<UsbException>(() => Finish(recovery));
            Check.Equal(operation, calls[^1]);
            Check.Equal(operation, error.Operation);
            Check.Equal(31, error.NativeErrorCode);
            Check.Equal((byte?)input.PipeId, error.PipeId);
            Check.Throws<InvalidOperationException>(() => session.Device.Read(input, Span<byte>.Empty));
            Finish(session.Device.MaintainPipeCore(input, true, false, Current, UnexpectedAbort, (h, p) => true, UnexpectedAbort));
            using var next = new Pending(session, input);
            next.Complete(0);
        }
    }

    private static void CloseDuringReset()
    {
        using var session = new Session();
        var input = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task maintenance = session.Device.MaintainPipeCore(input, true, true, Current, UnexpectedAbort, (h, p) =>
        {
            entered.Set();
            Check.True(release.Wait(TimeSpan.FromSeconds(10)) && !session.File.IsClosed);
            return true;
        }, UnexpectedAbort);
        Task close;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            close = session.Device.DisposeAsync().AsTask();
            Check.True(!close.IsCompleted);
        }
        finally { release.Set(); }
        Check.Throws<ObjectDisposedException>(() => Finish(maintenance));
        Finish(close);
        session.CheckClosed(1);
    }

    private static void Generations()
    {
        using var session = new Session();
        var view = session.Get(0);
        UsbEndpoint Initial() => session.Device.QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        UsbEndpoint original = Initial();
        UsbEndpoint associated = view.QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        byte active = 4;
        bool Set(nint handle, byte value)
        {
            Check.Equal((nint)Session.Initial, handle);
            active = value;
            return true;
        }
        bool Current(nint handle, out byte value) { value = active; return true; }
        void ReadEmpty(UsbEndpoint endpoint) => session.Device.ReadCore(endpoint, Span<byte>.Empty, Current,
            (handle, pipe, data, length, count, ov) => throw new Exception("空读不应进入 native。"));
        Finish(session.Device.SetAlternateSettingCore(null, 0, Set, UnexpectedAbort));
        Check.Equal((byte)0, active);
        Finish(session.Device.SetAlternateSettingCore(null, 4, Set, UnexpectedAbort));
        Check.Equal((byte)4, active);
        Check.Throws<InvalidOperationException>(() => ReadEmpty(original));
        Check.Throws<InvalidOperationException>(() => session.Device.GetMaximumTransferSizeBytes(original));
        ReadEmpty(Initial());
        ReadEmpty(associated);
        session.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => Finish(view.SetAlternateSettingAsync(4)));
        Check.Throws<ObjectDisposedException>(() => Finish(session.Device.SetAlternateSettingAsync(4)));
    }

    private static bool UnexpectedAbort(nint handle, byte pipe) => throw new Exception("空闲接口不应中止管道。");
    private static void Finish(Task task) => task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

    private static void DrainInterface()
    {
        using var session = new Session();
        var other = session.Get(0);
        var target = session.Get(1);
        var endpoints = target.QueryEndpointsCore(2, session.Describe, session.Pipe);
        using var first = new Pending(session, endpoints[0]);
        using var second = new Pending(session, endpoints[0]);
        using var third = new Pending(session, endpoints[1]);
        var aborted = new List<byte>();
        using var abortsSent = new ManualResetEventSlim();
        int setCalls = 0;
        Task change = session.Device.SetAlternateSettingCore(1, 9, (handle, value) =>
        {
            Check.Equal(Session.Associated(1), handle);
            Check.Equal((byte)9, value);
            Interlocked.Increment(ref setCalls);
            return true;
        }, (handle, pipe) =>
        {
            Check.Equal(Session.Associated(1), handle);
            aborted.Add(pipe);
            if (aborted.Count == 2) abortsSent.Set();
            return true;
        });
        try
        {
            Check.True(abortsSent.Wait(TimeSpan.FromSeconds(5)));
            Check.True(aborted.Order().SequenceEqual(new byte[] { 2, 0x81 }));
            Check.Throws<InvalidOperationException>(() => target.QueryEndpoints());
            Check.Throws<InvalidOperationException>(() => session.Device.GetPipeTimeoutMilliseconds(endpoints[0]));
            Check.Throws<InvalidOperationException>(() => Finish(target.SetAlternateSettingAsync(9)));
            using var unrelated = new Pending(session, other.QueryEndpointsCore(2, session.Describe, session.Pipe)[0]);
            first.Complete(995);
            third.Complete(0);
            Check.Equal(0, Volatile.Read(ref setCalls));
            Check.True(!change.IsCompleted);
            second.Complete(995);
            Finish(change);
            Check.True(!unrelated.Transfer.IsCompleted);
            unrelated.Complete(0);
        }
        finally { first.Dispose(); second.Dispose(); third.Dispose(); Finish(change); }
        Check.Equal(1, setCalls);
    }

    private static void AbortFailure()
    {
        using var session = new Session();
        var endpoints = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe);
        using var input = new Pending(session, endpoints[0]);
        using var output = new Pending(session, endpoints[1]);
        using var attempts = new CountdownEvent(2);
        int setCalls = 0;
        Task change = session.Device.SetAlternateSettingCore(0, 3, (h, v) => { setCalls++; return true; }, (h, pipe) =>
        {
            attempts.Signal();
            if (pipe != 0x81) return true;
            Marshal.SetLastPInvokeError(31);
            return false;
        });
        try
        {
            Check.True(attempts.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!change.IsCompleted);
        }
        finally { input.Complete(0); output.Complete(995); }
        UsbException error = Check.Throws<UsbException>(() => Finish(change));
        Check.Equal("WinUsb_AbortPipe", error.Operation);
        Check.Equal(31, error.NativeErrorCode);
        Check.Equal((byte?)0x81, error.PipeId);
        Check.Equal(0, setCalls);
        Check.Throws<InvalidOperationException>(() => session.Device.GetPipeTimeoutMilliseconds(endpoints[0]));
    }

    private static void SetFailure()
    {
        using var session = new Session();
        var view = session.Get(0);
        UsbEndpoint previous = view.QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        Task change = session.Device.SetAlternateSettingCore(0, 8, (h, v) =>
        { Marshal.SetLastPInvokeError(87); return false; }, UnexpectedAbort);
        var error = Check.Throws<UsbException>(() => Finish(change));
        Check.Equal("WinUsb_SetCurrentAlternateSetting", error.Operation);
        Check.Equal(87, error.NativeErrorCode);
        Check.Throws<InvalidOperationException>(() => session.Device.Read(previous, Span<byte>.Empty));
        using var next = new Pending(session, view.QueryEndpointsCore(2, session.Describe, session.Pipe)[0]);
        next.Complete(0);
    }

    private static void CloseDuringDrain()
    {
        using var session = new Session();
        UsbEndpoint endpoint = session.Get(0).QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        using var request = new Pending(session, endpoint);
        using var aborted = new ManualResetEventSlim();
        int sets = 0;
        Task change = session.Device.SetAlternateSettingCore(0, 1, (h, v) => { sets++; return true; },
            (h, pipe) => { aborted.Set(); return true; });
        Check.True(aborted.Wait(TimeSpan.FromSeconds(5)));
        Task close = session.Device.DisposeAsync().AsTask();
        Check.True(!close.IsCompleted && !session.File.IsClosed);
        request.Complete(995);
        Check.Throws<ObjectDisposedException>(() => Finish(change));
        Finish(close);
        session.CheckClosed(1);
        Check.Equal(0, sets);
    }

    private static void CloseDuringSet()
    {
        using var session = new Session();
        session.Get(0);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task change = session.Device.SetAlternateSettingCore(0, 1, (h, v) =>
        {
            entered.Set();
            Check.True(release.Wait(TimeSpan.FromSeconds(10)));
            Check.True(!session.File.IsClosed);
            return true;
        }, UnexpectedAbort);
        Task close;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            close = session.Device.DisposeAsync().AsTask();
            Check.True(!close.IsCompleted && !session.File.IsClosed);
        }
        finally { release.Set(); }
        Finish(change);
        Finish(close);
        session.CheckClosed(1);
    }

    private static void RawSetInterface()
    {
        using var session = new Session();
        UsbEndpoint old = session.Device.QueryEndpointsCore(2, session.Describe, session.Pipe)[0];
        byte selected = 0;
        int count = session.Device.ControlTransferCore(0x01, 0x0B, 9, 0, Span<byte>.Empty,
            (_, _, _, _, _, _) => throw new Exception("标准 SET_INTERFACE 应通过专用原生入口完成。"),
            (handle, value) => { Check.Equal((nint)Session.Initial, handle); selected = value; return true; },
            UnexpectedAbort);
        Check.Equal(0, count);
        Check.Equal((byte)9, selected);
        Check.Throws<InvalidOperationException>(() => session.Device.GetPipeTimeoutMilliseconds(old));
        Check.Throws<ArgumentException>(() => session.Device.ControlTransfer(0x01, 0x0B, 256, 0, Span<byte>.Empty));
    }

    private sealed class Pending : IDisposable
    {
        internal readonly Task<int> Transfer;
        private nint _event;
        private int _error;

        internal Pending(Session session, UsbEndpoint endpoint)
        {
            Transfer = session.Device.TransferAsyncCore(endpoint, new byte[1], endpoint.IsIn,
                (nint handle, out byte setting) => { setting = 4; return true; },
                (h, pipe, data, len, count, ov) =>
                {
                    _event = ov->EventHandle & ~(nint)1;
                    Marshal.SetLastPInvokeError(997);
                    return false;
                }, (nint h, NativeOverlapped* ov, out uint count) =>
                {
                    count = 1;
                    int error = Volatile.Read(ref _error);
                    Marshal.SetLastPInvokeError(error);
                    return error == 0;
                });
        }

        internal void Complete(int error)
        {
            if (_event == 0) return;
            Volatile.Write(ref _error, error);
            Check.True(Kernel32Native.SetEvent(_event));
            _event = 0;
            if (error == 0) Finish(Transfer);
            else Check.Equal(error, Check.Throws<UsbException>(() => Finish(Transfer)).NativeErrorCode);
        }

        public void Dispose() => Complete(0);
    }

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
                Check.True(ov != null && count == null);
                ov->InternalHigh = (nint)length;
                return true;
            }
            bool Result(nint handle, NativeOverlapped* ov, out uint count)
            {
                Check.Equal((nint)Session.Initial, handle);
                count = (uint)ov->InternalHigh;
                return true;
            }
            Check.Equal(1, session.Device.ReadCore(endpoints[0], new byte[1], Current, Transfer, Result));
            Check.Equal(2, session.Device.WriteCore(endpoints[1], new byte[2], Current, Transfer, Result));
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
            uint maximum = session.Device.GetMaximumTransferSizeCore(endpoints[1], Current,
                (nint handle, byte pipe, uint policy, ref uint length, void* data) =>
                {
                    Check.Equal(expected, handle);
                    Check.Equal(endpoints[1].PipeId, pipe);
                    Check.Equal(8u, policy);
                    *(uint*)data = 1024u << index;
                    return true;
                });
            Check.Equal(1024u << index, maximum);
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
                }, file => true, Check.RawIoDisabled);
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
