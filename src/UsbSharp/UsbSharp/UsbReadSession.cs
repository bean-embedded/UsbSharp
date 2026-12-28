using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using UsbSharp.Interop;
using UsbSharp.Transfers;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

/// <summary>按原生提交顺序交付一个 IN 端点的数据块。每次仅允许一笔尚未结束的领取。</summary>
#if WINDOWS
public sealed class UsbReadSession : IAsyncDisposable
#else
internal sealed class UsbReadSession : IAsyncDisposable
#endif
{
    private readonly object _gate; // 与设备接纳、维护、关闭共用同一把锁。
    private readonly Slot[] _slots;
    private readonly Queue<Slot> _order;
    private readonly byte _pipe;
    private readonly OverlappedRequest.SubmitNative _submit;
    private readonly OverlappedRequest.QueryNative _query;
    private readonly OverlappedRequest.CancelNative _cancel;
    private readonly Action _releaseEndpoint;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started, _stopped;
    private int _pending;
    private Exception? _fault, _closeError;
    private Waiter? _waiter, _idleWaiter;

    internal UsbReadSession(object gate, byte pipe, int size, int depth, OverlappedRequest.SubmitNative submit,
        OverlappedRequest.QueryNative query, OverlappedRequest.CancelNative cancel, Action releaseEndpoint)
    {
        (_gate, _pipe, _submit, _query, _cancel, _releaseEndpoint) = (gate, pipe, submit, query, cancel, releaseEndpoint);
        _order = new(depth);
        _slots = new Slot[depth];
        try { for (int i = 0; i < depth; i++) _slots[i] = new Slot(this, size); }
        catch { foreach (var slot in _slots) slot?.Close(); throw; }
    }

    /// <summary>领取下一块数据，按实际长度交付。归还该块后才允许再次使用对应的槽。</summary>
    /// <remarks>令牌只取消本次领取，预读继续。每个返回值直接等待一次。</remarks>
    /// <exception cref="OperationCanceledException">本次领取被所传令牌取消。</exception>
    /// <exception cref="InvalidOperationException">已有领取在等待。</exception>
    /// <exception cref="ObjectDisposedException">会话正常关闭。</exception>
    /// <exception cref="UsbException">原生读取失败，全部请求排空后报告首次故障。</exception>
    public ValueTask<UsbReadBlock> ReadAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_waiter is not null) throw new InvalidOperationException("已有一笔领取正在等待。");
            if (!_stopped)
            {
                if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<UsbReadBlock>(cancellationToken);
                if (!_started)
                {
                    _started = true;
                    foreach (var slot in _slots) { Submit(slot); if (_stopped) break; }
                }
                if (!_stopped && TryTake(out var block)) return new(block);
            }
            if (_closed.Task.IsCompleted) return ValueTask.FromException<UsbReadBlock>(ReadError());
            var waiter = _waiter = _idleWaiter ?? new Waiter(this);
            _idleWaiter = null;
            return waiter.Begin(_stopped ? default : cancellationToken);
        }
    }

    private sealed class Waiter(UsbReadSession owner) : IValueTaskSource<UsbReadBlock>
    {
        private ManualResetValueTaskSourceCore<UsbReadBlock> _source = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;
        private CancellationToken _token;
        private bool _reusable;

        internal ValueTask<UsbReadBlock> Begin(CancellationToken token)
        {
            _token = token;
            _reusable = true;
            if (token.CanBeCanceled)
                _registration = token.UnsafeRegister(static w => ((Waiter)w!).Cancel(), this);
            return new(this, _source.Version);
        }

        private void Cancel()
        {
            lock (owner._gate)
            {
                if (owner._waiter != this || owner._stopped) return;
                owner._waiter = null;
                _source.SetException(new OperationCanceledException(_token));
            }
        }

        internal void Complete(UsbReadBlock block)
        {
            Unregister();
            _source.SetResult(block);
        }

        internal void Fail(Exception error)
        {
            Unregister();
            _source.SetException(error);
        }

        private void Unregister()
        {
            // 旧取消回调可能已启动并正在等设备锁。此时不能把同一对象交给下一笔。
            if (_token.CanBeCanceled) _reusable = _registration.Unregister();
        }

        public UsbReadBlock GetResult(short token)
        {
            lock (owner._gate)
            {
                if (_source.GetStatus(token) == ValueTaskSourceStatus.Pending) throw new InvalidOperationException("领取尚未完成。");
                try { return _source.GetResult(token); }
                finally
                {
                    // 旧结果可以晚于下一次领取才被消费。只在 GetResult 后释放结果和递增版本。
                    _source.Reset();
                    _token = default;
                    _registration = default;
                    if (_reusable && !owner._stopped) owner._idleWaiter ??= this;
                }
            }
        }
        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _source.OnCompleted(continuation, state, token, flags);
    }

    private bool TryTake(out UsbReadBlock block)
    {
        if (_order.TryPeek(out var slot) && slot.Status == State.Ready)
        {
            _order.Dequeue();
            slot.Status = State.Held;
            block = new(slot, ++slot.Generation);
            return true;
        }
        block = default;
        return false;
    }

    private unsafe void Submit(Slot slot)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        // 锁内入队正好对应实际原生提交顺序，与槽号无关。
        _order.Enqueue(slot);
        slot.Native[0] = new() { EventHandle = slot.Event.SafeWaitHandle.DangerousGetHandle() | 1 };
        bool immediate;
        slot.Arm();
        try
        {
            fixed (byte* bytes = slot.Buffer)
            fixed (NativeOverlapped* ov = slot.Native)
                immediate = _submit(bytes, (uint)slot.Buffer.Length, ov);
            if (!immediate)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error != NativeConstants.ERROR_IO_PENDING) throw new UsbException("WinUsb_ReadPipe", error, _pipe);
            }
        }
        catch (Exception ex)
        {
            slot.MarkReady();
            Stop(ex);
            return;
        }
        _pending++;
        if (immediate) Observe(slot);
    }

    private unsafe void Observe(Slot slot)
    {
        lock (_gate)
        {
            if (slot.Status != State.Pending) return;
            uint count;
            int error;
            try
            {
                fixed (NativeOverlapped* ov = slot.Native) error = _query(ov, out count) ? 0 : Marshal.GetLastPInvokeError();
            }
            catch (Exception ex)
            {
                // 此时原生指针仍被驱动使用。即使事件不再触发，也继续查询直至终态。
                slot.StartRetry();
                Stop(ex);
                return;
            }
            if (error is NativeConstants.ERROR_IO_PENDING or NativeConstants.ERROR_IO_INCOMPLETE) return;
            _pending--;
            slot.MarkReady();
            if (_stopped) { FinishIfDrained(); return; }
            if (error != 0) { Stop(new UsbException("WinUsb_GetOverlappedResult", error, _pipe)); return; }
            if (count > slot.Buffer.Length) { Stop(new InvalidDataException("完成长度超过读取缓冲区。")); return; }
            slot.Count = (int)count;
            if (_waiter is { } waiter && TryTake(out var block))
            {
                _waiter = null;
                waiter.Complete(block);
            }
        }
    }

    private Exception ReadError() => _fault ?? new ObjectDisposedException(nameof(UsbReadSession));

    /// <summary>停止预读并排空所有已提交的请求。已交付的数据可使用到归还。</summary>
    /// <exception cref="UsbException">请求中止失败。会话仍等待驱动报告终态。</exception>
    public ValueTask DisposeAsync()
    {
        lock (_gate) { Stop(null); return new(_closed.Task); }
    }

    private unsafe void Stop(Exception? error)
    {
        if (_stopped) return;
        _stopped = true;
        _fault = error;
        foreach (var slot in _slots)
        {
            if (slot.Status != State.Pending) continue;
            try
            {
                fixed (NativeOverlapped* ov = slot.Native)
                    if (!_cancel(ov) && Marshal.GetLastPInvokeError() is int code && code != NativeConstants.ERROR_NOT_FOUND)
                        _closeError ??= new UsbException("CancelIoEx", code, _pipe);
            }
            catch (Exception ex) { _closeError ??= ex; }
        }
        FinishIfDrained();
    }

    private void FinishIfDrained()
    {
        if (_pending != 0) return;
        foreach (var slot in _slots) slot.Close();
        _order.Clear();
        _releaseEndpoint();
        if (_closeError is null) _closed.SetResult(); else _closed.SetException(_closeError);
        if (_waiter is { } waiter)
        {
            _waiter = null;
            waiter.Fail(ReadError());
        }
    }

    internal enum State { Free, Pending, Ready, Held }
    internal sealed class Slot
    {
        // 空闲或已借出时，等待注册不能把整台设备永久保活。
        private sealed class WaitTarget { internal Slot? Pending; }
        private readonly WaitTarget _target = new();
        private readonly UsbReadSession _owner;
        internal byte[] Buffer;
        internal NativeOverlapped[] Native = OperatingSystem.IsWindows()
            ? GC.AllocateArray<NativeOverlapped>(1, pinned: true) : throw new PlatformNotSupportedException();
        internal readonly AutoResetEvent Event;
        private readonly RegisteredWaitHandle _wait;
        private Timer? _retry;
        internal long Generation;
        internal int Count;
        internal State Status;

        internal Slot(UsbReadSession owner, int size)
        {
            _owner = owner;
            Buffer = GC.AllocateArray<byte>(size, pinned: true);
            Event = new(false);
            try { _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(Event, static (s, _) => Volatile.Read(ref ((WaitTarget)s!).Pending)?.Observe(), _target, -1, false); }
            catch { Event.Dispose(); throw; }
        }
        internal void Arm()
        {
            Status = State.Pending;
            Volatile.Write(ref _target.Pending, this);
        }
        internal void MarkReady()
        {
            Volatile.Write(ref _target.Pending, null);
            Status = State.Ready;
        }
        private void Observe() => _owner.Observe(this);
        internal void StartRetry() => _retry ??= new Timer(static s => ((Slot)s!).Observe(), this, 10, 10);
        internal ReadOnlyMemory<byte> GetData(long generation)
        {
            lock (_owner._gate)
            {
                ObjectDisposedException.ThrowIf(Status != State.Held || Generation != generation, typeof(UsbReadBlock));
                return Buffer.AsMemory(0, Count);
            }
        }
        internal void Return(long generation)
        {
            lock (_owner._gate)
            {
                if (Status != State.Held || Generation != generation) return;
                Status = State.Free;
                if (_owner._stopped) Buffer = []; else _owner.Submit(this);
            }
        }
        internal void Close()
        {
            _wait.Unregister(null);
            _retry?.Dispose();
            Event.Dispose();
            Native = [];
            if (Status != State.Held) Buffer = [];
        }
    }
}

/// <summary>一块借用的输入数据。副本共享同一借用期限。</summary>
#if WINDOWS
public readonly struct UsbReadBlock : IDisposable
#else
internal readonly struct UsbReadBlock : IDisposable
#endif
{
    private readonly UsbReadSession.Slot? _slot;
    private readonly long _generation;
    internal UsbReadBlock(UsbReadSession.Slot slot, long generation) => (_slot, _generation) = (slot, generation);
    /// <summary>实际收到的字节。支持跨 await 使用，在归还前完成最后一次访问。</summary>
    /// <exception cref="ObjectDisposedException">块未经初始化或已归还。</exception>
    public ReadOnlyMemory<byte> Data => (_slot ?? throw new ObjectDisposedException(nameof(UsbReadBlock))).GetData(_generation);
    /// <summary>归还块并允许补投。可重复调用，已关闭的会话只释放存储。</summary>
    public void Dispose() => _slot?.Return(_generation);
}
