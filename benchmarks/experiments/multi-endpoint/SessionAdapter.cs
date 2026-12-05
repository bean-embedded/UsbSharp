using System.Runtime.InteropServices;

namespace UsbSharp.Benchmarks;

internal sealed class SessionAdapter : IDisposable
{
    private readonly MultiEndpointSession _session;
    private readonly Request[][] _requests;

    internal SessionAdapter(UsbDevice device, Dictionary<byte, UsbEndpoint> endpoints, WaitHandle wake, int depth)
    {
        _session = Open(device, endpoints, wake, depth);
        _requests = Enumerable.Range(0, 3).Select(p => Enumerable.Range(0, p == 2 ? depth : 1)
            .Select(s => new Request(_session.GetSlot(p, s))).ToArray()).ToArray();
    }

    internal static MultiEndpointSession Open(UsbDevice device, Dictionary<byte, UsbEndpoint> endpoints, WaitHandle wake, int depth, bool indexedWait = false) =>
        new(device, [new(endpoints[0x83], 512, 1), new(endpoints[0x01], 7 * CanLoopbackStream.TxSize, 1), new(endpoints[0x81], 4096, depth)], wake, indexedWait);

    internal byte[] Buffer(int pipe, int index) => _session.GetSlot(pipe, index).Buffer;
    internal CanPending Submit(byte address, int index, Memory<byte> buffer, CancellationToken token)
    {
        int pipe = address switch { 0x83 => 0, 0x01 => 1, 0x81 => 2, _ => throw new ArgumentOutOfRangeException(nameof(address)) };
        var slot = _session.GetSlot(pipe, index);
        if (!slot.Buffer.AsMemory(0, buffer.Length).Equals(buffer)) throw new ArgumentException("缓冲区必须属于此槽。");
        slot.Submit(buffer.Length, token);
        return new CanPending(_requests[pipe][index]);
    }
    internal bool Wait(int timeout) => _session.Wait(timeout);
    internal Task Cancel() { _session.CancelPending(); return Task.CompletedTask; }
    public void Dispose() => _session.Dispose();
    private sealed class Request(MultiEndpointSession.Slot slot) : ICanPending
    {
        public bool IsCompleted => slot.IsCompleted;
        public int Result(CancellationToken token = default) => slot.Result(token);
    }
}

internal static class SwitchProbe
{
    [DllImport("switches.dll", EntryPoint = "switches")]
    internal static extern long Snapshot();
}
