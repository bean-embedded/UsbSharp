using System.Runtime.InteropServices;
using UsbSharp.Interop;
using UsbSharp.Transfers;

namespace UsbSharp;

// 单一消费者依次投递、等待、领取和关闭。调用方先排空此会话，再关闭设备。
internal sealed unsafe class MultiEndpointSession : IDisposable
{
    internal readonly record struct Pipe(UsbEndpoint Endpoint, int Capacity, int Depth);
    private readonly Slot[][] _pipes;
    private readonly WaitHandle[] _handles;
    private readonly WaitHit[]? _indexedHits;
    private bool _disposed;
    private long _nextSequence;

    internal delegate (OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
        OverlappedRequest.CancelNative Cancel, Action Release) Bind(UsbEndpoint endpoint);

    internal MultiEndpointSession(UsbDevice device, ReadOnlySpan<Pipe> pipes, WaitHandle? wake = null, bool indexedWait = false)
        : this(pipes, e => device.BindTransferExperiment(e), wake, indexedWait) { }

    internal MultiEndpointSession(ReadOnlySpan<Pipe> pipes, Bind bind, WaitHandle? wake = null, bool indexedWait = false)
    {
        if (pipes.Length is < 1 or > 62) throw new ArgumentOutOfRangeException(nameof(pipes));
        _pipes = new Slot[pipes.Length][];
        _handles = new WaitHandle[pipes.Length + 1];
        if (indexedWait) _indexedHits = new WaitHit[pipes.Length];
        _handles[^1] = wake ?? CancellationToken.None.WaitHandle;
        HashSet<(byte?, byte)> seen = [];
        long bytes = 0;
        try
        {
            for (int i = 0; i < pipes.Length; ++i)
            {
                var (endpoint, capacity, depth) = pipes[i];
                ArgumentNullException.ThrowIfNull(endpoint);
                if (capacity <= 0 || depth is < 1 or > 64 || (bytes += (long)capacity * depth) > 64L * 1024 * 1024)
                    throw new ArgumentOutOfRangeException(nameof(pipes));
                if (!seen.Add((endpoint.AssociatedInterfaceIndex, endpoint.PipeId))) throw new ArgumentException("同一端点重复配置。");
                var native = bind(endpoint);
                var slots = _pipes[i] = new Slot[depth];
                for (int j = 0; j < depth; ++j)
                    slots[j] = new(this, endpoint.PipeId, capacity, native.Submit, native.Query, native.Cancel, native.Release);
            }
        }
        catch { foreach (var pipe in _pipes) if (pipe is not null) foreach (var slot in pipe) slot?.Signal.Dispose(); throw; }
    }

    internal Slot GetSlot(int pipe, int slot) => _pipes[pipe][slot];

    internal readonly record struct WaitHit(Slot? Slot, long Sequence);

    internal bool Wait(int milliseconds) => WaitIndex(milliseconds) != WaitHandle.WaitTimeout;

    internal WaitHit WaitForSlot(int milliseconds)
    {
        if (_indexedHits is { } hits)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            for (int pipe = 0; pipe < hits.Length; ++pipe)
            {
                var first = FirstSlot(_pipes[pipe]);
                _handles[pipe] = first.Signal;
                hits[pipe] = new(first, first.Sequence);
            }
            int index = WaitHandle.WaitAny(_handles, milliseconds);
            return (uint)index < (uint)hits.Length ? hits[index] : default;
        }

        int i = WaitIndex(milliseconds);
        if ((uint)i >= (uint)_pipes.Length) return default; // timeout or submit queue
        // The single owner has not rebuilt the wait set or submitted another request yet.
        foreach (var slot in _pipes[i])
            if (ReferenceEquals(slot.Signal, _handles[i])) return new(slot, slot.Sequence);
        throw new InvalidOperationException("等待句柄没有对应槽位。");
    }

    private int WaitIndex(int milliseconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        for (int i = 0; i < _pipes.Length; ++i)
            _handles[i] = FirstSlot(_pipes[i]).Signal;
        return WaitHandle.WaitAny(_handles, milliseconds);
    }

    private static Slot FirstSlot(Slot[] slots)
    {
        var first = slots[0];
        foreach (var slot in slots)
            if (slot.Sequence < first.Sequence) first = slot;
        return first;
    }

    internal void CancelPending()
    {
        List<Exception>? failures = null;
        foreach (var pipe in _pipes) foreach (var slot in pipe)
            try { slot.Cancel(); } catch (Exception e) { (failures ??= []).Add(e); }
        if (failures is not null) throw new AggregateException(failures);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { CancelPending(); }
        finally
        {
            foreach (var pipe in _pipes) foreach (var slot in pipe)
            {
                if (slot.Pending)
                    try { slot.Result(); } catch (Exception) when (!slot.Pending) { }
                slot.Signal.Dispose();
            }
        }
    }

    // Updated only by the owner, sampled at window boundaries by the consumer.
    internal sealed class PollCounters
    {
        private long _polls, _skipped;
        internal void Poll() => Interlocked.Increment(ref _polls);
        internal void Skip() => Interlocked.Increment(ref _skipped);
        internal (long Polls, long Skipped) Snapshot() => (Interlocked.Read(ref _polls), Interlocked.Read(ref _skipped));
    }

    internal sealed class Slot(MultiEndpointSession owner, byte pipeId, int capacity,
        OverlappedRequest.SubmitNative submit, OverlappedRequest.QueryNative query,
        OverlappedRequest.CancelNative cancel, Action release)
    {
        internal byte[] Buffer { get; } = GC.AllocateArray<byte>(capacity, pinned: true);
        private readonly NativeOverlapped[] _storage = GC.AllocateArray<NativeOverlapped>(1, pinned: true);
        internal readonly ManualResetEvent Signal = new(false);
        private readonly WaitHandle[] _cancelWait = new WaitHandle[2];
        internal long Sequence { get; private set; } = long.MaxValue;
        internal bool Pending => Sequence != long.MaxValue;
        private bool _observed, _cancelAccepted;
        private int _length;
        private CancellationToken _stop;
        internal bool IsCompleted => Pending && (_observed || (_observed = Signal.WaitOne(0)));

        internal bool CheckReady(WaitHit hit, PollCounters? counters)
        {
            if (!Pending) return false;
            if (_observed) return true;
            if (ReferenceEquals(hit.Slot, this) && hit.Sequence == Sequence)
            {
                counters?.Skip();
                return _observed = true;
            }
            counters?.Poll();
            return _observed = Signal.WaitOne(0);
        }

        internal void Submit(int length, CancellationToken stop)
        {
            ObjectDisposedException.ThrowIf(owner._disposed, owner);
            if (Pending) throw new InvalidOperationException("先领取本槽上一笔结果。");
            if ((uint)length > (uint)Buffer.Length) throw new ArgumentOutOfRangeException(nameof(length));
            stop.ThrowIfCancellationRequested();
            Signal.Reset();
            _storage[0] = new() { EventHandle = Signal.SafeWaitHandle.DangerousGetHandle() | 1 };
            fixed (byte* data = Buffer) fixed (NativeOverlapped* ov = _storage)
            {
                bool immediate = submit(data, (uint)length, ov);
                int error = immediate ? 0 : Marshal.GetLastPInvokeError();
                if (!immediate && error != NativeConstants.ERROR_IO_PENDING) throw new UsbException("WinUSB submit", error, pipeId);
                _stop = stop;
                _length = length;
                Sequence = ++owner._nextSequence;
                _cancelAccepted = false;
                _observed = immediate;
                if (immediate) Signal.Set();
            }
        }

        internal int Result(CancellationToken waitToken = default)
        {
            if (!Pending) throw new InvalidOperationException("此槽没有可领取的请求。");
            Exception? coordinationError = null;
            fixed (NativeOverlapped* ov = _storage)
            {
                while (true)
                {
                    waitToken.ThrowIfCancellationRequested();
                    if (!_observed && coordinationError is null)
                    {
                        if (waitToken.CanBeCanceled)
                        {
                            _cancelWait[0] = Signal;
                            _cancelWait[1] = waitToken.WaitHandle;
                            WaitHandle.WaitAny(_cancelWait);
                            waitToken.ThrowIfCancellationRequested();
                        }
                        else Signal.WaitOne();
                    }
                    _observed = false;
                    Signal.Reset();
                    bool ok;
                    uint count;
                    try { ok = query(ov, out count); }
                    catch (Exception e)
                    {
                        // 查询异常可能消耗唯一的通知。继续查询至终态，随后向调用方交付第一次错误。
                        coordinationError ??= e;
                        waitToken = default;
                        Thread.Sleep(1);
                        continue;
                    }
                    int error = ok ? 0 : Marshal.GetLastPInvokeError();
                    if (error is NativeConstants.ERROR_IO_PENDING or NativeConstants.ERROR_IO_INCOMPLETE)
                    {
                        if (coordinationError is not null) Thread.Sleep(1);
                        continue;
                    }
                    Signal.Reset();
                    Sequence = long.MaxValue;
                    release();
                    if (coordinationError is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(coordinationError);
                    if (_cancelAccepted && error == NativeConstants.ERROR_OPERATION_ABORTED) throw new OperationCanceledException(_stop);
                    if (!ok) throw new UsbException("WinUsb_GetOverlappedResult", error, pipeId);
                    if (count > _length) throw new InvalidDataException("完成长度超过投递长度。");
                    return (int)count;
                }
            }
        }

        internal void Cancel()
        {
            if (!Pending || _cancelAccepted) return;
            fixed (NativeOverlapped* ov = _storage)
            {
                _cancelAccepted = cancel(ov);
                if (!_cancelAccepted && Marshal.GetLastPInvokeError() is int error && error != NativeConstants.ERROR_NOT_FOUND)
                    throw new UsbException("CancelIoEx", error, pipeId);
            }
        }
    }
}
