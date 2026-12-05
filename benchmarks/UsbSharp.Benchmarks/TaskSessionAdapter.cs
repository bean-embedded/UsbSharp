using System.Runtime.ExceptionServices;

namespace UsbSharp.Benchmarks;

// 只有所有者线程操作原生会话。调用方处理完结果后显式归还槽。
internal sealed class TaskSessionAdapter : IDisposable
{
    internal interface IRequest
    {
        int Index { get; }
        int Length { get; }
        CancellationToken Token { get; }
        void SetResult(int count);
        void SetCanceled(CancellationToken token);
        bool TrySetException(Exception error);
    }

    private sealed class Request(int index, int length, CancellationToken token)
        : TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously), IRequest
    {
        public int Index { get; } = index;
        public int Length { get; } = length;
        public CancellationToken Token { get; } = token;
    }

    // 仅所有者线程发布结果。负代数表示在途，正代数表示终态，归还后置零。
    internal sealed class ResultSlot(int index, CompletionSignal signal) : IRequest
    {
        public int Index { get; } = index;
        public int Length { get; private set; }
        public CancellationToken Token { get; private set; }
        internal CompletionSignal Signal => signal;
        private long _generation, _state;
        private int _count;
        private ExceptionDispatchInfo? _error;

        internal Receipt Begin(int length, CancellationToken token)
        {
            long generation = checked(++_generation);
            Length = length;
            Token = token;
            Volatile.Write(ref _state, -generation);
            return new(this, generation);
        }

        public void SetResult(int count)
        {
            _count = count;
            Volatile.Write(ref _state, _generation);
        }

        public void SetCanceled(CancellationToken token) => TrySetException(new OperationCanceledException(token));
        public bool TrySetException(Exception error)
        {
            if (Volatile.Read(ref _state) >= 0) return false;
            _error = ExceptionDispatchInfo.Capture(error);
            Volatile.Write(ref _state, _generation);
            return true;
        }

        internal bool IsCompleted(long generation)
        {
            long state = Volatile.Read(ref _state);
            if (state == generation) return true;
            if (state == -generation) return false;
            throw new InvalidOperationException("凭据不属于该槽当前的请求。");
        }

        internal int Result(long generation)
        {
            if (!IsCompleted(generation)) throw new InvalidOperationException("本次请求尚未结束。");
            _error?.Throw();
            return _count;
        }

        internal void ThrowIfFailed(long generation)
        {
            if (IsCompleted(generation)) _error?.Throw();
        }

        internal void Release()
        {
            Volatile.Write(ref _state, 0);
            _error = null;
            Token = default;
        }
    }

    // 单消费者持有从提交到消费结束的凭据。槽引用同时标识会话和槽号。
    internal readonly record struct Receipt(ResultSlot Slot, long Generation)
    {
        internal bool IsCompleted => Slot.IsCompleted(Generation);
        internal int Result() => Slot.Result(Generation);
        internal async Task<int> WaitAsync(CancellationToken token)
        {
            while (!IsCompleted) await Slot.Signal.WaitAsync(token);
            return Result();
        }
    }

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Queue<IRequest> _queue = new();
    private readonly IRequest?[] _leases;
    private readonly ResultSlot[]? _results;
    private readonly byte[][] _buffers;
    private readonly Thread _owner;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;

    internal CompletionSignal? ScanSignal { get; }

    private readonly bool _reuseWaitHit;
    internal MultiEndpointSession.PollCounters? PollCounters { get; }

    internal FixedConsumerSignal? FixedConsumer => ScanSignal as FixedConsumerSignal;

    internal TaskSessionAdapter(int depth, Func<WaitHandle, MultiEndpointSession> open, bool notifyAfterScan = false, bool reuseResults = false, bool fixedConsumer = false, bool reuseWaitHit = false)
    {
        _reuseWaitHit = reuseWaitHit;
        if (reuseWaitHit && !fixedConsumer) throw new ArgumentException("命中复用实验需要固定消费者。", nameof(reuseWaitHit));
        if (fixedConsumer && Environment.GetEnvironmentVariable("USBSHARP_WAIT_POLLS") == "1") PollCounters = new();
        if (fixedConsumer && !reuseResults) throw new ArgumentException("固定消费者使用槽位凭据。", nameof(fixedConsumer));
        if (notifyAfterScan || reuseResults) ScanSignal = fixedConsumer ? new FixedConsumerSignal() : new CompletionSignal();
        _buffers = new byte[2 + depth][];
        _leases = new IRequest?[_buffers.Length];
        if (reuseResults) _results = Enumerable.Range(0, _buffers.Length).Select(i => new ResultSlot(i, ScanSignal!)).ToArray();
        _owner = new Thread(() => Run(open)) { IsBackground = true, Name = "WinUSB Task session" };
        try { _owner.Start(); _ready.Task.GetAwaiter().GetResult(); }
        catch { if (_owner.IsAlive) _owner.Join(); _wake.Dispose(); FixedConsumer?.Dispose(); throw; }
    }

    internal byte[] Buffer(byte endpoint, int slot = 0) => _buffers[Index(endpoint, slot)];

    private int Index(byte endpoint, int slot) => endpoint switch
    {
        0x83 when slot == 0 => 0,
        0x01 when slot == 0 => 1,
        0x81 when (uint)slot < _buffers.Length - 2 => 2 + slot,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal CanPending Submit(byte endpoint, int slot, Memory<byte> buffer, CancellationToken token)
    {
        int index = Index(endpoint, slot);
        if (buffer.Length > _buffers[index].Length || !_buffers[index].AsMemory(0, buffer.Length).Equals(buffer))
            throw new ArgumentException("缓冲区必须属于该槽。", nameof(buffer));
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_leases[index] is not null) throw new InvalidOperationException("上一笔请求的缓冲区尚未归还。");
            IRequest request;
            CanPending pending;
            if (_results is not null)
            {
                var result = _results[index];
                pending = new(result.Begin(buffer.Length, token));
                request = result;
            }
            else
            {
                var source = new Request(index, buffer.Length, token);
                pending = new(source.Task);
                request = source;
            }
            _leases[index] = request;
            _queue.Enqueue(request);
            _wake.Set();
            return pending;
        }
    }

    internal void Return(byte endpoint, int slot, CanPending completed)
    {
        int index = Index(endpoint, slot);
        lock (_gate)
        {
            bool ownsLease = _leases[index] switch
            {
                Request request => request.Task == completed.Task,
                ResultSlot result => result == completed.Receipt.Slot,
                _ => false
            };
            if (!ownsLease || !completed.IsCompleted)
                throw new InvalidOperationException("只能在本次请求完成并消费后归还缓冲区。");
            completed.Receipt.Slot?.Release();
            _leases[index] = null;
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            if (_closing) return;
            _closing = true;
            _wake.Set();
        }
    }

    private void Run(Func<WaitHandle, MultiEndpointSession> open)
    {
        Exception? failure = null;
        try
        {
            using var session = open(_wake);
            var slots = new MultiEndpointSession.Slot[_leases.Length];
            var pending = new IRequest?[slots.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i] = i < 2 ? session.GetSlot(i, 0) : session.GetSlot(2, i - 2);
                _buffers[i] = slot.Buffer;
            }
            BenchmarkEvents.Log.SessionOwner();
            _ready.SetResult();
            bool cancelled = false;
            MultiEndpointSession.WaitHit hit = default;
            var counters = PollCounters;
            bool checkHitOrCount = _reuseWaitHit || counters is not null;
            while (true)
            {
                bool published = false;
                bool closing;
                while (true)
                {
                    IRequest? request;
                    lock (_gate)
                    {
                        closing = _closing;
                        if (!_queue.TryDequeue(out request)) break;
                    }
                    if (closing) { request.SetCanceled(request.Token); published = true; continue; }
                    try
                    {
                        slots[request.Index].Submit(request.Length, request.Token);
                        pending[request.Index] = request;
                    }
                    catch (OperationCanceledException e) { request.SetCanceled(e.CancellationToken); published = true; }
                    catch (Exception e) { request.TrySetException(e); published = true; }
                }
                if (closing && !cancelled) { session.CancelPending(); cancelled = true; }
                bool inFlight = false;
                for (int i = 0; i < pending.Length; i++)
                {
                    if (pending[i] is not { } request) continue;
                    bool ready = checkHitOrCount ? slots[i].CheckReady(hit, counters) : slots[i].IsCompleted;
                    if (!ready) { inFlight = true; continue; }
                    pending[i] = null;
                    published = true;
                    try { request.SetResult(slots[i].Result()); }
                    catch (OperationCanceledException e) { request.SetCanceled(e.CancellationToken); }
                    catch (Exception e) { request.TrySetException(e); }
                }
                if (published) ScanSignal?.Notify();
                if (closing && !inFlight) break;
                if (_reuseWaitHit) hit = session.WaitForSlot(Timeout.Infinite);
                else session.Wait(Timeout.Infinite);
            }
        }
        catch (Exception e) { failure = e; }
        finally
        {
            // 原生会话先完成取消和排空，再向调用方发布未交付的故障。
            lock (_gate)
            {
                _closing = true;
                if (failure is not null)
                    foreach (var request in _leases) request?.TrySetException(failure);
            }
            if (failure is null) _ended.SetResult();
            else { ScanSignal?.Notify(); _ready.TrySetException(failure); _ended.SetException(failure); }
        }
    }

    public void Dispose()
    {
        Stop();
        _owner.Join();
        _wake.Dispose();
        FixedConsumer?.Dispose();
        _ended.Task.GetAwaiter().GetResult();
    }
}
