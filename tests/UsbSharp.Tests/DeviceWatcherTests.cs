using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Discovery;
using UsbSharp.Interop;

internal static class DeviceWatcherTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Watch: 后台读取失败时立即报告，不依赖下一条设备通知", BackgroundReadFailure),
        ("Watcher: 枚举期间的重复到达与同路径重连", () => StartupAndReconnect().GetAwaiter().GetResult()),
        ("Watcher: 积压溢出使旧编号失效并重扫", () => OverflowRescan().GetAwaiter().GetResult()),
        ("Watcher: 枚举遇到热拔出时重新取得快照", () => RetryEnumeration().GetAwaiter().GetResult()),
        ("Watcher: 取消等待或枚举失败后注销", () => Cleanup().GetAwaiter().GetResult()),
        ("Watcher: 变长通知的 Unicode 路径边界", NotificationPath),
        ("System: 真实无窗口通知注册、枚举与注销", () => NativeRegistration().GetAwaiter().GetResult()),
    ];

    private static void BackgroundReadFailure()
    {
        var read = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var errors = new StringWriter();
        var observed = Usb2CanFdWatchSample.ObserveReadAsync(read.Task, 7, TextWriter.Null, errors);
        Check.True(!observed.IsCompleted);
        read.SetException(new IOException("模拟 IN 读取失败"));
        observed.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Check.True(errors.ToString().Contains("#7") && errors.ToString().Contains("模拟 IN 读取失败"));
    }

    private sealed class Registration : IDisposable
    {
        internal UsbNotificationQueue Queue { get; private set; } = null!;
        internal int CloseCount { get; private set; }
        internal IDisposable Register(Guid guid, UsbNotificationQueue queue) { Queue = queue; return this; }
        public void Dispose() => CloseCount++;
    }

    private static async Task<UsbDeviceChange> Next(IAsyncEnumerator<UsbDeviceChange> reader)
    {
        Check.True(await reader.MoveNextAsync());
        return reader.Current;
    }

    private static async Task StartupAndReconnect()
    {
        var registration = new Registration();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var guid = Guid.NewGuid();
        var changes = UsbDeviceWatcher.WatchCore(guid, registration.Register, id =>
        {
            var queue = registration.Queue;
            queue.Post(new(NoticeKind.Arrival, "usb#a"));
            queue.Post(new(NoticeKind.Removal, "usb#unknown"));
            queue.Post(new(NoticeKind.Removal, "usb#A"));
            queue.Post(new(NoticeKind.Arrival, "usb#a"));
            return [new UsbDeviceInfo("USB#A", id)];
        }, limit.Token);
        await using (var reader = changes.GetAsyncEnumerator())
        {
            var first = await Next(reader);
            Check.Equal(UsbDeviceChangeKind.Present, first.Kind);
            Check.Equal(guid, first.Device.InterfaceClassGuid);
            Check.Equal(first with { Kind = UsbDeviceChangeKind.Removed }, await Next(reader));
            var second = await Next(reader);
            Check.Equal(UsbDeviceChangeKind.Arrived, second.Kind);
            Check.True(second.Generation > first.Generation);
        }
        Check.Equal(1, registration.CloseCount);
    }

    private static async Task OverflowRescan()
    {
        var registration = new Registration();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int scans = 0;
        var changes = UsbDeviceWatcher.WatchCore(Guid.NewGuid(), registration.Register, id =>
        {
            if (++scans == 2) registration.Queue.Post(new(NoticeKind.Arrival, "B"));
            return [new UsbDeviceInfo("A", id)];
        }, limit.Token);
        await using var reader = changes.GetAsyncEnumerator();
        var first = await Next(reader);
        for (int i = 0; i <= UsbNotificationQueue.Capacity; i++)
            registration.Queue.Post(new(NoticeKind.Arrival, "stale"));
        Check.Equal(first with { Kind = UsbDeviceChangeKind.Invalidated }, await Next(reader));
        var refreshed = await Next(reader);
        Check.Equal(first.Device, refreshed.Device);
        Check.Equal(UsbDeviceChangeKind.Present, refreshed.Kind);
        Check.True(refreshed.Generation > first.Generation);
        var arrival = await Next(reader);
        Check.Equal("B", arrival.Device.DevicePath);
        Check.Equal(UsbDeviceChangeKind.Arrived, arrival.Kind);
        Check.Equal(2, scans);
    }

    private static async Task RetryEnumeration()
    {
        var registration = new Registration();
        int scans = 0;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = UsbDeviceWatcher.WatchCore(Guid.NewGuid(), registration.Register, id =>
        {
            if (++scans == 1) throw new UsbException("SetupDiGetDeviceInterfaceDetailW", 1167);
            return [new UsbDeviceInfo("retained", id)];
        }, limit.Token).GetAsyncEnumerator();
        Check.Equal("retained", (await Next(reader)).Device.DevicePath);
        Check.Equal(2, scans);
    }

    private static async Task Cleanup()
    {
        var registration = new Registration();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = UsbDeviceWatcher.WatchCore(Guid.NewGuid(), registration.Register, _ => [], limit.Token).GetAsyncEnumerator();
        var waiting = reader.MoveNextAsync().AsTask();
        Check.True(!waiting.IsCompleted);
        limit.Cancel();
        try { await waiting; throw new InvalidOperationException("等待未被取消。"); }
        catch (OperationCanceledException error) { Check.Equal(limit.Token, error.CancellationToken); }
        Check.Equal(1, registration.CloseCount);

        var failing = new Registration();
        var failure = new UsbException("SetupDiGetDeviceInterfaceDetailW", 1167);
        await using var other = UsbDeviceWatcher.WatchCore(Guid.NewGuid(), failing.Register, _ => throw failure, default).GetAsyncEnumerator();
        try { await Next(other); throw new InvalidOperationException("没有报告枚举错误。"); }
        catch (UsbException error) { Check.True(ReferenceEquals(failure, error)); }
        Check.Equal(1, failing.CloseCount);
    }

    private static void NotificationPath()
    {
        byte[] bytes = new byte[40];
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            nint data = pinned.AddrOfPinnedObject();
            Marshal.WriteInt16(data, 24, '板');
            Marshal.WriteInt16(data, 26, 'A');
            string path = CfgMgrNotification.CopyPath(data, 30);
            Check.Throws<InvalidDataException>(() => CfgMgrNotification.CopyPath(data, 28));
            Check.Throws<InvalidDataException>(() => CfgMgrNotification.CopyPath(data, 29));
            Marshal.WriteInt16(data, 24, 0);
            Check.Equal("板A", path);
            Check.Throws<InvalidDataException>(() => CfgMgrNotification.CopyPath(data, 30));
            Marshal.WriteInt32(data, 0, 2);
            Check.Throws<InvalidDataException>(() => CfgMgrNotification.CopyPath(data, 30));
        }
        finally { pinned.Free(); }
    }

    private static async Task NativeRegistration()
    {
        // 独立 GUID 不会收到其他测试设备的通知。首次 MoveNext 完成注册和枚举后等待事件。
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = UsbDeviceWatcher.WatchAsync(Guid.NewGuid(), limit.Token).GetAsyncEnumerator();
        var waiting = reader.MoveNextAsync().AsTask();
        Check.True(!waiting.IsCompleted);
        limit.Cancel();
        try { await waiting; throw new InvalidOperationException("应取消原生监听。"); }
        catch (OperationCanceledException error) { Check.Equal(limit.Token, error.CancellationToken); }
    }
}
