using System.Runtime.ExceptionServices;
using System.Diagnostics;

namespace UsbSharp.Benchmarks;

// 控制命令仍走异步 API。仅回环数据窗口使用三个固定线程，各自同步等待一个端点。
internal sealed class CanPipeWorkers : IDisposable
{
    private readonly AutoResetEvent _completion = new(false);
    private readonly Dictionary<byte, Pipe> _pipes = new(3);
    private readonly List<Action> _restore = new(3);
    private readonly List<Func<Task>> _abort = new(3);

    internal SessionAdapter? Session { get; private set; }

    internal static CanPipeWorkers OpenSession(UsbDevice device, Dictionary<byte, UsbEndpoint> endpoints, int depth)
    {
        var workers = new CanPipeWorkers();
        try { workers.Session = new SessionAdapter(device, endpoints, workers._completion, depth); return workers; }
        catch { workers.Dispose(); throw; }
    }

    internal static CanPipeWorkers Open(UsbDevice device, Dictionary<byte, UsbEndpoint> endpoints)
    {
        var workers = new CanPipeWorkers();
        try
        {
            foreach (byte address in new byte[] { 0x81, 0x83, 0x01 })
            {
                var endpoint = endpoints[address];
                uint original = device.GetPipeTimeoutMilliseconds(endpoint);
                // 同步读取在空闲时定期返回，以便在终止时退出；短超时不重发 OUT。
                device.SetPipeTimeoutMilliseconds(endpoint, endpoint.IsIn ? 250u : 3000u);
                workers._restore.Add(() => device.SetPipeTimeoutMilliseconds(endpoint, original));
                var pipe = new Pipe(address, (buffer, stop) =>
                    device.TransferWhileRunning(endpoint, buffer.Span, stop), workers.Wake);
                workers._pipes.Add(address, pipe);
                workers._abort.Add(() => pipe.IsCompleted ? Task.CompletedTask : device.AbortPipeAsync(endpoint));
            }
            return workers;
        }
        catch (Exception initial)
        {
            try { workers.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(initial, cleanup); }
            throw;
        }
    }

    internal CanPending Submit(byte address, Memory<byte> buffer, CancellationToken stop, int slot = 0)
    {
        if (Session is not null) return Session.Submit(address, slot, buffer, stop);
        var pipe = _pipes[address];
        pipe.Submit(buffer, stop);
        return new CanPending(pipe);
    }

    internal void Wake() => _completion.Set();
    internal void WaitForCompletion(long deadline)
    {
        double remaining = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), deadline).TotalMilliseconds;
        if (remaining <= 0) return;
        int timeout = (int)Math.Ceiling(remaining);
        if (Session is not null) Session.Wait(timeout);
        else _completion.WaitOne(timeout);
    }

    internal Task AbortPendingAsync() => Session?.Cancel() ?? Task.WhenAll(_abort.Select(abort => abort()));

    public void Dispose()
    {
        foreach (var pipe in _pipes.Values) pipe.Dispose();
        try { Session?.Dispose(); } finally { _completion.Dispose(); }
        List<Exception>? failures = null;
        foreach (var restore in _restore)
        {
            try { restore(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException("恢复管道超时失败。", failures);
    }

    internal sealed class Pipe : IDisposable, ICanPending
    {
        private readonly AutoResetEvent _submit = new(false);
        private readonly ManualResetEventSlim _done = new(true, 0);
        private readonly Thread _thread;
        private Memory<byte> _buffer;
        private CancellationToken _stop;
        private int _count;
        private ExceptionDispatchInfo? _error;
        private volatile bool _closing;
        public bool IsCompleted => _done.IsSet;

        internal Pipe(byte address, Func<Memory<byte>, CancellationToken, int> transfer, Action wake)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = $"CAN Bulk 0x{address:X2}" };
            _thread.Start();
            void Run()
            {
                while (true)
                {
                    _submit.WaitOne();
                    if (_closing) return;
                    try
                    {
                        while (true)
                        {
                            _stop.ThrowIfCancellationRequested();
                            ObjectDisposedException.ThrowIf(_closing, this);
                            try { _count = transfer(_buffer, _stop); break; }
                            catch (UsbException ex) when (ex.NativeErrorCode == 995 && _stop.IsCancellationRequested)
                            { throw new OperationCanceledException("已中止当前传输。", ex, _stop); }
                            catch (UsbException ex) when ((address & 0x80) != 0 && ex.NativeErrorCode == 121) { }
                        }
                    }
                    catch (Exception ex) { _error = ExceptionDispatchInfo.Capture(ex); }
                    _done.Set();
                    wake();
                }
            }
        }

        internal void Submit(Memory<byte> buffer, CancellationToken stop)
        {
            if (!IsCompleted) throw new InvalidOperationException("同一端点已有在途请求。");
            _buffer = buffer;
            _stop = stop;
            _error = null;
            _done.Reset();
            _submit.Set();
        }

        public int Result(CancellationToken token = default)
        {
            _done.Wait(token);
            _error?.Throw();
            return _count;
        }

        public void Dispose()
        {
            _closing = true;
            _submit.Set();
            _thread.Join();
            _submit.Dispose();
            _done.Dispose();
        }
    }
}

internal interface ICanPending
{
    bool IsCompleted { get; }
    int Result(CancellationToken token = default);
}

// 普通模式保存独立 Task，工作线程模式借用端点槽，调用方在再次投递前消费结果。
internal readonly struct CanPending
{
    internal Task<int>? Task { get; }
    private readonly ICanPending? _pipe;
    internal TaskSessionAdapter.Receipt Receipt { get; }
    internal CanPending(TaskSessionAdapter.Receipt receipt) => Receipt = receipt;
    internal CanPending(Task<int> task) => Task = task;
    internal CanPending(ICanPending pipe) => _pipe = pipe;
    internal bool Active => Task is not null || _pipe is not null || Receipt.Slot is not null;
    internal bool IsCompleted => Task?.IsCompleted ?? _pipe?.IsCompleted ?? Receipt.IsCompleted;
    internal int GetResult() => Task is not null ? Task.GetAwaiter().GetResult() : _pipe?.Result() ?? Receipt.Result();

    internal void ThrowIfFailed()
    {
        if (Task is { } task && (task.IsFaulted || task.IsCanceled)) task.GetAwaiter().GetResult();
        Receipt.Slot?.ThrowIfFailed(Receipt.Generation);
    }

    internal Task<int> WaitAsync(CancellationToken token) => Task?.WaitAsync(token) ?? AsTask(token)!;

    // 仅周期报告和排空使用。常规收发循环直接消费已经完成的结果。
    internal Task<int>? AsTask(CancellationToken token = default)
    {
        if (Receipt.Slot is not null) return Receipt.WaitAsync(token);
        if (_pipe is null) return Task;
        try { return System.Threading.Tasks.Task.FromResult(_pipe.Result(token)); }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
        { return System.Threading.Tasks.Task.FromCanceled<int>(ex.CancellationToken); }
        catch (Exception ex) { return System.Threading.Tasks.Task.FromException<int>(ex); }
    }
}
