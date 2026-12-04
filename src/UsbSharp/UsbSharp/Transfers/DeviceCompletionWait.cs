namespace UsbSharp.Transfers;

// 实验用。每个快照包含池内所有事件，包括非队首 IN。仅槽创建和销毁会更换快照。
internal sealed class DeviceCompletionWait : IDisposable
{
    private readonly object _gate = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly List<(AutoResetEvent Signal, Action Notify)> _slots = [];
    private readonly List<AutoResetEvent> _retired = [];
    private readonly Thread _thread;
    private bool _closing, _stopped;

    internal DeviceCompletionWait()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = "UsbSharp native completions" };
        try { _thread.UnsafeStart(); }
        catch { _changed.Dispose(); throw; }
    }

    internal void Register(AutoResetEvent signal, Action notify)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            if (_slots.Count == 63) throw new NotSupportedException("实验线程最多等待 63 个管道事件。");
            _slots.Add((signal, notify));
            _changed.Set();
        }
    }

    internal void Retire(AutoResetEvent signal)
    {
        lock (_gate)
        {
            int index = _slots.FindIndex(entry => entry.Signal == signal);
            if (index < 0) return;
            _slots.RemoveAt(index);
            if (_stopped) { signal.Dispose(); return; }
            _retired.Add(signal);
            _changed.Set();
        }
    }

    private void Run()
    {
        while (true)
        {
            WaitHandle[] handles;
            Action[] callbacks;
            lock (_gate)
            {
                // 上一个 WaitAny 和批量扫描均已退出，现可释放被移除的原生句柄。
                foreach (var signal in _retired) signal.Dispose();
                _retired.Clear();
                if (_closing)
                {
                    _stopped = true;
                    _changed.Dispose();
                    return;
                }
                handles = new WaitHandle[_slots.Count + 1];
                callbacks = new Action[_slots.Count];
                handles[0] = _changed;
                for (int i = 0; i < callbacks.Length; ++i)
                    (handles[i + 1], callbacks[i]) = _slots[i];
            }
            int ready;
            while ((ready = WaitHandle.WaitAny(handles)) != 0)
            {
                callbacks[ready - 1]();
                for (int i = 1; i < handles.Length; ++i)
                    if (i != ready && handles[i].WaitOne(0)) callbacks[i - 1]();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (!_closing) { _closing = true; _changed.Set(); }
        }
        if (Thread.CurrentThread != _thread) _thread.Join();
    }
}
