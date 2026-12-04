using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using UsbSharp.Interop;
using UsbSharp.Transfers;

namespace UsbSharp.Benchmarks;

// 内部持续读取实验。消费结果和归还缓冲区是两个独立步骤。
internal sealed class ReusableReadSession : IAsyncDisposable
{
    private readonly Slot[] _slots;
    private readonly ManualResetEvent _exit = new(false);
    private readonly Thread? _dispatcher;
    private Task? _dispose;
    private int _stopping;
    private readonly object _closeLock = new();
    internal int Depth => _slots.Length;

    internal unsafe ReusableReadSession(UsbDevice device, UsbEndpoint endpoint, int depth, int size, bool batch)
        : this(device.BindReadExperiment(endpoint), depth, size, batch) { }

    internal ReusableReadSession((OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
        OverlappedRequest.CancelNative Cancel, Action Release) io, int depth, int size, bool batch)
    {
        if (depth is < 1 or > 63 || size <= 0) throw new ArgumentOutOfRangeException();
        _slots = new Slot[depth];
        try
        {
            for (int i = 0; i < depth; i++) _slots[i] = new Slot(this, io, size, !batch);
            if (batch)
            {
                WaitHandle[] handles = [_exit, .. _slots.Select(s => (WaitHandle)s.Signal)];
                _dispatcher = new Thread(() => Dispatch(handles)) { IsBackground = true, Name = "USB 实验读取完成" };
                _dispatcher.Start();
            }
        }
        catch { foreach (var slot in _slots) slot?.Dispose(); _exit.Dispose(); throw; }
    }

    private void Dispatch(WaitHandle[] handles)
    {
        int index;
        while ((index = WaitHandle.WaitAny(handles)) != 0)
        {
            _slots[index - 1].Observe();
            for (int i = 0; i < _slots.Length; i++)
                if (i != index - 1 && _slots[i].Signal.WaitOne(0)) _slots[i].Observe();
        }
    }

    internal Operation Submit(int index) => _slots[index].Start();
    internal void CancelPending()
    {
        Interlocked.Exchange(ref _stopping, 1);
        foreach (var slot in _slots) slot.Cancel(null);
    }

    public ValueTask DisposeAsync()
    {
        lock (_closeLock) return new(_dispose ??= Close());
    }

    private async Task Close()
    {
        CancelPending();
        await Task.WhenAll(_slots.Select(s => s.Drained())).ConfigureAwait(false);
        _exit.Set();
        _dispatcher?.Join();
        foreach (var slot in _slots) slot.Dispose();
        _exit.Dispose();
    }

    internal readonly struct Operation(Slot slot, long generation, short version) : IDisposable
    {
        internal ValueTask<int> Completion => slot.TakeCompletion(generation, version);
        internal ReadOnlyMemory<byte> Data => slot.Data(generation);
        internal void Cancel() => slot.Cancel(generation);
        public void Dispose() => slot.Return(generation);
    }

    internal sealed class Slot : IValueTaskSource<int>, IDisposable
    {
        private enum State { Free, Pending, Complete, Consumed }
        private readonly ReusableReadSession _owner;
        private readonly (OverlappedRequest.SubmitNative Submit, OverlappedRequest.QueryNative Query,
            OverlappedRequest.CancelNative Cancel, Action Release) _io;
        private byte[] _buffer;
        private bool _disposed;
        private NativeOverlapped[] _native = GC.AllocateArray<NativeOverlapped>(1, pinned: true);
        private readonly RegisteredWaitHandle? _wait;
        internal readonly AutoResetEvent Signal = new(false);
        private ManualResetValueTaskSourceCore<int> _result = new() { RunContinuationsAsynchronously = true };
        private State _state;
        private long _generation;
        private int _length;
        private bool _completionTaken;
        private bool _cancelAccepted;
        private Exception? _cancelError, _queryError;
        private Timer? _queryRetry;
        private TaskCompletionSource? _drained;
        internal Slot(ReusableReadSession owner, (OverlappedRequest.SubmitNative, OverlappedRequest.QueryNative,
            OverlappedRequest.CancelNative, Action) io, int size, bool register)
        {
            _owner = owner;
            _io = io;
            try
            {
                _buffer = GC.AllocateArray<byte>(size, pinned: true);
                if (register) _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(Signal,
                    static (s, _) => ((Slot)s!).Observe(), this, Timeout.Infinite, false);
            }
            catch { Signal.Dispose(); throw; }
        }

        internal unsafe Operation Start()
        {
            lock (this)
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _owner._stopping) != 0, _owner);
                if (_state != State.Free) throw new InvalidOperationException("上笔读取仍在途或缓冲区尚未归还。");
                _generation++;
                _result.Reset();
                _length = 0;
                _completionTaken = false;
                _cancelAccepted = false;
                _cancelError = null;
                _queryError = null;
                _native[0] = new() { EventHandle = Signal.SafeWaitHandle.DangerousGetHandle() | 1 };
                bool immediate;
                int error;
                try
                {
                    fixed (byte* buffer = _buffer) fixed (NativeOverlapped* ov = _native)
                        immediate = _io.Submit(buffer, (uint)_buffer.Length, ov);
                    error = immediate ? 0 : Marshal.GetLastPInvokeError();
                }
                catch (Exception ex) { Complete(ex); return new(this, _generation, _result.Version); }
                if (error is not (0 or NativeConstants.ERROR_IO_PENDING)) Complete(new UsbException("WinUsb_ReadPipe", error));
                else
                {
                    _state = State.Pending;
                    if (immediate) Observe();
                }
                return new(this, _generation, _result.Version);
            }
        }

        internal unsafe void Observe()
        {
            lock (this)
            {
                if (_state != State.Pending) return;
                uint count;
                int error;
                try
                {
                    fixed (NativeOverlapped* ov = _native)
                        error = _io.Query(ov, out count) ? 0 : Marshal.GetLastPInvokeError();
                }
                catch (Exception ex)
                {
                    _queryError ??= ex;
                    ScheduleQueryRetry();
                    return;
                }
                if (error is NativeConstants.ERROR_IO_INCOMPLETE or NativeConstants.ERROR_IO_PENDING)
                {
                    _queryRetry?.Change(10, Timeout.Infinite);
                    return;
                }
                _io.Release();
                Exception? failure = _queryError ?? (error switch
                {
                    NativeConstants.ERROR_OPERATION_ABORTED when _cancelAccepted => new OperationCanceledException(new CancellationToken(true)),
                    0 when count > _buffer.Length => new InvalidDataException("读取长度超过缓冲区。"),
                    0 => _cancelError,
                    _ => new UsbException("WinUsb_GetOverlappedResult", error)
                });
                if (failure is null) _length = (int)count;
                Complete(failure);
            }
        }

        // 通知可能已经被消费。仅在查询抛异常后安装单次计时器，直到观察到本笔原生终态。
        private void ScheduleQueryRetry()
        {
            if (_queryRetry is null)
            {
                long generation = _generation;
                _queryRetry = new Timer(_ =>
                {
                    lock (this)
                    {
                        // Dispose 后仍可能收到已排队的回调。
                        if (_generation == generation) Observe();
                    }
                }, null, Timeout.Infinite, Timeout.Infinite);
            }
            _queryRetry.Change(10, Timeout.Infinite);
        }

        private void Complete(Exception? error)
        {
            _queryRetry?.Dispose();
            _queryRetry = null;
            _state = State.Complete;
            if (error is null) _result.SetResult(_length); else _result.SetException(error);
            _drained?.TrySetResult();
        }

        internal unsafe void Cancel(long? generation)
        {
            lock (this)
            {
                if (_state != State.Pending || _cancelAccepted || (generation.HasValue && generation != _generation)) return;
                fixed (NativeOverlapped* ov = _native) _cancelAccepted = _io.Cancel(ov);
                if (!_cancelAccepted && Marshal.GetLastPInvokeError() is int error && error != NativeConstants.ERROR_NOT_FOUND)
                    _cancelError = new UsbException("CancelIoEx", error);
            }
        }

        internal Task Drained()
        {
            lock (this) return _state != State.Pending ? Task.CompletedTask : (_drained ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }

        internal ValueTask<int> TakeCompletion(long generation, short version)
        {
            lock (this)
            {
                if (generation != _generation || _completionTaken) throw new InvalidOperationException("读取结果只能领取一次。");
                _completionTaken = true;
                return new(this, version);
            }
        }

        public int GetResult(short token)
        {
            lock (this)
            {
                if (_state != State.Complete || token != _result.Version) throw new InvalidOperationException("读取未完成或结果已消费。");
                _state = State.Consumed;
                return _result.GetResult(token);
            }
        }
        public ValueTaskSourceStatus GetStatus(short token) => _result.GetStatus(token);
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _result.OnCompleted(continuation, state, token, flags);
        internal ReadOnlyMemory<byte> Data(long generation)
        {
            lock (this)
            {
                if (generation != _generation || _state != State.Consumed) throw new InvalidOperationException("缓冲区未交付或已归还。");
                return _buffer.AsMemory(0, _length);
            }
        }
        internal void Return(long generation)
        {
            lock (this)
            {
                if (generation != _generation || _state != State.Consumed) throw new InvalidOperationException("结果未消费或缓冲区已归还。");
                _state = State.Free;
                if (_disposed) _buffer = [];
            }
        }
        public void Dispose()
        {
            lock (this)
            {
                _disposed = true;
                _wait?.Unregister(null);
                Signal.Dispose();
                _native = [];
                if (_state == State.Free) _buffer = [];
            }
        }
    }
}
