namespace UsbSharp.Linux;

// Internal single-consumer experiment. A wake is only a hint: recheck the original
// tasks, including the current head of each ordered stream, after every wake.
internal sealed class UsbfsCompletionSignal
{
    private readonly object gate = new();
    private bool ready;

    internal void Notify()
    {
        lock (gate)
        {
            if (ready) return;
            ready = true;
            Monitor.Pulse(gate);
        }
    }

    internal bool Wait(int milliseconds)
    {
        lock (gate)
        {
            if (!ready && !Monitor.Wait(gate, milliseconds)) return false;
            bool signaled = ready;
            ready = false;
            return signaled;
        }
    }
}
