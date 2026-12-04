namespace UsbSharp.Transfers;

/// <summary>会话内复用事件及其线程池等待，每个在途请求独占一个槽。</summary>
internal sealed class PipeEventPool(DeviceCompletionWait? deviceWait = null) : IDisposable
{
    private readonly DeviceCompletionWait? _deviceWait = deviceWait;
    private readonly Stack<Slot> _idle = new(4);
    private bool _closed;

    internal Slot Rent()
    {
        lock (_idle)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return _idle.TryPop(out var slot) ? slot : new Slot(this);
        }
    }

    private void Return(Slot slot)
    {
        lock (_idle)
        {
            if (!_closed && _idle.Count < 4) _idle.Push(slot);
            else slot.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_idle)
        {
            _closed = true;
            while (_idle.TryPop(out var slot)) slot.Dispose();
        }
        _deviceWait?.Dispose();
    }

    internal sealed class Slot : IDisposable
    {
        // 等待注册只持有当前目标。槽空闲时，回调不会把整个设备会话保活。
        private sealed class Target
        {
            internal OverlappedRequest? Request;
            internal void Notify() => Volatile.Read(ref Request)?.OnSignal();
        }
        private readonly Target _target = new();
        private readonly PipeEventPool _pool;
        private readonly RegisteredWaitHandle? _wait;
        private readonly DeviceCompletionWait? _registeredDeviceWait;
        internal AutoResetEvent Event { get; } = new(false);

        internal Slot(PipeEventPool pool)
        {
            _pool = pool;
            try
            {
                // 每个信号只有这一处等待者。结果查询始终 bWait=false，不会再次消费事件。
                if (pool._deviceWait is { } coordinator)
                {
                    coordinator.Register(Event, _target.Notify);
                    _registeredDeviceWait = coordinator;
                }
                else _wait = ThreadPool.UnsafeRegisterWaitForSingleObject(Event, static (state, _) =>
                    ((Target)state!).Notify(), _target, Timeout.Infinite, false);
            }
            catch { Event.Dispose(); throw; }
        }

        internal void Attach(OverlappedRequest request) => Volatile.Write(ref _target.Request, request);

        internal void Return()
        {
            Volatile.Write(ref _target.Request, null);
            _pool.Return(this);
        }

        // 调用方丢弃未关闭的空闲会话时，也要解除长驻等待。
        ~Slot() => CloseEvent();

        public void Dispose()
        {
            CloseEvent();
            GC.SuppressFinalize(this);
        }

        private void CloseEvent()
        {
            if (_registeredDeviceWait is { } coordinator) coordinator.Retire(Event);
            else
            {
                _wait?.Unregister(null);
                Event?.Dispose();
            }
        }
    }
}
