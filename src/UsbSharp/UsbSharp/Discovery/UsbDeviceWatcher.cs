using System.Runtime.CompilerServices;
using System.Threading.Channels;
using UsbSharp.Interop;

namespace UsbSharp.Discovery;

/// <summary>设备接口的连接变化类型。</summary>
public enum UsbDeviceChangeKind
{
    /// <summary>初始枚举或重扫时已存在。</summary>
    Present,
    /// <summary>接口已到达。</summary>
    Arrived,
    /// <summary>接口已移除。</summary>
    Removed,
    /// <summary>通知历史不完整，重扫前原连接编号失效。</summary>
    Invalidated
}

/// <summary>一次监听内的接口变化。同一路径重新出现时使用新的 Generation。</summary>
public sealed record UsbDeviceChange(UsbDeviceChangeKind Kind, UsbDeviceInfo Device, long Generation);

/// <summary>无窗口的 Windows 设备接口监听。</summary>
public static class UsbDeviceWatcher
{
    /// <summary>首次迭代时注册通知并枚举当前接口。取消或退出 await foreach 会注销通知。</summary>
    /// <remarks>每次迭代独立计数。调用方拥有自己打开的 UsbDevice 会话。</remarks>
    public static IAsyncEnumerable<UsbDeviceChange> WatchAsync(Guid interfaceClass, CancellationToken cancellationToken = default)
        => WatchCore(interfaceClass, CfgMgrNotification.Register, UsbDeviceEnumerator.Enumerate, cancellationToken);

    /// <summary>监听指定 VID/PID 的通用 WinUSB 接口。移除通知使用到达时保存的路径和代数。</summary>
    public static IAsyncEnumerable<UsbDeviceChange> WatchAsync(ushort vendorId, ushort productId, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<UsbDeviceInfo> Enumerate(Guid _) => UsbDeviceEnumerator.Enumerate(vendorId, productId);
        return WatchCore(UsbDeviceEnumerator.WinUsbInterfaceClass, CfgMgrNotification.Register, Enumerate, cancellationToken,
            path => UsbDeviceEnumerator.MatchesWinUsbArrival(path, vendorId, productId));
    }

    internal static async IAsyncEnumerable<UsbDeviceChange> WatchCore(Guid interfaceClass,
        Func<Guid, UsbNotificationQueue, IDisposable> register, Func<Guid, IReadOnlyList<UsbDeviceInfo>> enumerate,
        [EnumeratorCancellation] CancellationToken cancellationToken, Func<string, bool>? matchesArrival = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queue = new UsbNotificationQueue();
        using var registration = register(interfaceClass, queue);
        var active = new Dictionary<string, UsbDeviceChange>(StringComparer.OrdinalIgnoreCase);
        long generation = 0;

        UsbDeviceChange? Add(UsbDeviceInfo device, UsbDeviceChangeKind kind)
        {
            if (active.ContainsKey(device.DevicePath)) return null;
            var change = new UsbDeviceChange(kind, device, checked(++generation));
            active.Add(device.DevicePath, change);
            return change;
        }

        // 启动即枚举；枚举过程中到达的通知已在队列里，随后按顺序处理。
        UsbInterfaceNotice notice = UsbInterfaceNotice.Rescan;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (notice.Kind)
            {
                case NoticeKind.Rescan:
                    foreach (var old in active.Values)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return old with { Kind = UsbDeviceChangeKind.Invalidated };
                    }
                    active.Clear();
                    // 拔出可能发生在 SetupAPI 枚举到路径、取得路径详情之前。
                    // 此时丢弃此次枚举结果，从头尝试一次。持续失败由调用方观察。
                    IReadOnlyList<UsbDeviceInfo> snapshot;
                    try { snapshot = enumerate(interfaceClass); }
                    catch (UsbException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        snapshot = enumerate(interfaceClass);
                    }
                    foreach (var device in snapshot)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (Add(device, UsbDeviceChangeKind.Present) is { } present) yield return present;
                    }
                    break;
                case NoticeKind.Arrival:
                    if (active.ContainsKey(notice.Path!) || (matchesArrival is not null && !matchesArrival(notice.Path!))) break;
                    var info = new UsbDeviceInfo(notice.Path!, interfaceClass);
                    if (Add(info, UsbDeviceChangeKind.Arrived) is { } added) yield return added;
                    break;
                case NoticeKind.Removal:
                    if (active.Remove(notice.Path!, out var removed))
                        yield return removed with { Kind = UsbDeviceChangeKind.Removed };
                    break;
            }
            notice = await queue.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

internal enum NoticeKind { Arrival, Removal, Rescan }
internal readonly record struct UsbInterfaceNotice(NoticeKind Kind, string? Path)
{
    internal static UsbInterfaceNotice Rescan => new(NoticeKind.Rescan, null);
}

internal sealed class UsbNotificationQueue
{
    internal const int Capacity = 256;
    private readonly object _writers = new();
    private readonly Channel<UsbInterfaceNotice> _channel = Channel.CreateBounded<UsbInterfaceNotice>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });

    internal void Post(UsbInterfaceNotice notice)
    {
        lock (_writers)
        {
            if (notice.Kind != NoticeKind.Rescan && _channel.Writer.TryWrite(notice)) return;
            // 满队列或损坏事件意味着顺序已不可信。用重扫标记替换积压，随后仍可记录新的变化。
            while (_channel.Reader.TryRead(out _)) { }
            _channel.Writer.TryWrite(UsbInterfaceNotice.Rescan);
        }
    }

    internal ValueTask<UsbInterfaceNotice> ReadAsync(CancellationToken token) => _channel.Reader.ReadAsync(token);
}
