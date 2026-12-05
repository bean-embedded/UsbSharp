using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace UsbSharp.Benchmarks;

// 仅诊断窗口使用。记录 await 实际注册的续体进入 GetResult 的次数。
internal sealed class ConsumerResumeProbe
{
    internal long Deadline;
    private bool _registered;
    private int _resumes;
    private int _beforeFirst;

    internal ObservedWait<T> Observe<T>(ValueTask<T> wait, int consumed) => new(wait.GetAwaiter(), this, consumed);

    internal readonly struct ObservedWait<T>(ValueTaskAwaiter<T> inner, ConsumerResumeProbe probe, int consumed)
        : ICriticalNotifyCompletion
    {
        public ObservedWait<T> GetAwaiter() => this;
        public bool IsCompleted => inner.IsCompleted;
        public void GetResult()
        {
            inner.GetResult();
            if (!probe._registered) return;
            probe._registered = false;
            if (Stopwatch.GetTimestamp() >= probe.Deadline) return;
            if (probe._resumes++ == 0) probe._beforeFirst = consumed;
        }
        public void OnCompleted(Action next) { probe._registered = true; inner.OnCompleted(next); }
        public void UnsafeOnCompleted(Action next) { probe._registered = true; inner.UnsafeOnCompleted(next); }
    }

    internal void Report(int completed)
    {
        int before = _resumes > 0 ? _beforeFirst : completed;
        Console.WriteLine("ConsumerResumes=" + JsonSerializer.Serialize(new { Resumes = _resumes, BeforeFirst = before,
            Harvested = completed - before, Completed = completed }));
    }
}
