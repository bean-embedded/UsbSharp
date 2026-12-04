namespace UsbSharp.Benchmarks;

// 只有所有者线程操作原生会话。调用方处理完结果后显式归还槽。
internal sealed class TaskSessionAdapter : IDisposable
{
    private sealed class Request(int index, int length, CancellationToken token)
        : TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
    {
        internal readonly int Index = index;
        internal readonly int Length = length;
        internal readonly CancellationToken Token = token;
    }

    private readonly object _gate = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Queue<Request> _queue = new();
    private readonly Request?[] _leases;
    private readonly byte[][] _buffers;
    private readonly Thread _owner;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closing;

    internal CompletionSignal? ScanSignal { get; }

    internal TaskSessionAdapter(int depth, Func<WaitHandle, MultiEndpointSession> open, bool notifyAfterScan = false)
    {
        if (notifyAfterScan) ScanSignal = new CompletionSignal();
        _buffers = new byte[2 + depth][];
        _leases = new Request?[_buffers.Length];
        _owner = new Thread(() => Run(open)) { IsBackground = true, Name = "WinUSB Task session" };
        try { _owner.Start(); _ready.Task.GetAwaiter().GetResult(); }
        catch { if (_owner.IsAlive) _owner.Join(); _wake.Dispose(); throw; }
    }

    internal byte[] Buffer(byte endpoint, int slot = 0) => _buffers[Index(endpoint, slot)];

    private int Index(byte endpoint, int slot) => endpoint switch
    {
        0x83 when slot == 0 => 0,
        0x01 when slot == 0 => 1,
        0x81 when (uint)slot < _buffers.Length - 2 => 2 + slot,
        _ => throw new ArgumentOutOfRangeException(nameof(slot))
    };

    internal Task<int> Submit(byte endpoint, int slot, Memory<byte> buffer, CancellationToken token)
    {
        int index = Index(endpoint, slot);
        if (buffer.Length > _buffers[index].Length || !_buffers[index].AsMemory(0, buffer.Length).Equals(buffer))
            throw new ArgumentException("缓冲区必须属于该槽。", nameof(buffer));
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_leases[index] is not null) throw new InvalidOperationException("上一笔请求的缓冲区尚未归还。");
            var request = new Request(index, buffer.Length, token);
            _leases[index] = request;
            _queue.Enqueue(request);
            _wake.Set();
            return request.Task;
        }
    }

    internal void Return(byte endpoint, int slot, Task<int> completed)
    {
        int index = Index(endpoint, slot);
        lock (_gate)
        {
            if (_leases[index]?.Task != completed || !completed.IsCompleted)
                throw new InvalidOperationException("只能在本次请求完成并消费后归还缓冲区。");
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
            var pending = new Request?[slots.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i] = i < 2 ? session.GetSlot(i, 0) : session.GetSlot(2, i - 2);
                _buffers[i] = slot.Buffer;
            }
            _ready.SetResult();
            bool cancelled = false;
            while (true)
            {
                bool published = false;
                bool closing;
                while (true)
                {
                    Request? request;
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
                    catch (Exception e) { request.SetException(e); published = true; }
                }
                if (closing && !cancelled) { session.CancelPending(); cancelled = true; }
                bool inFlight = false;
                for (int i = 0; i < pending.Length; i++)
                {
                    if (pending[i] is not { } request) continue;
                    if (!slots[i].IsCompleted) { inFlight = true; continue; }
                    pending[i] = null;
                    published = true;
                    try { request.SetResult(slots[i].Result()); }
                    catch (OperationCanceledException e) { request.SetCanceled(e.CancellationToken); }
                    catch (Exception e) { request.SetException(e); }
                }
                if (published) ScanSignal?.Notify();
                if (closing && !inFlight) break;
                session.Wait(Timeout.Infinite);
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
        _ended.Task.GetAwaiter().GetResult();
    }
}
