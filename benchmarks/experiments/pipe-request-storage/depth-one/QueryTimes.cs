using System.Diagnostics;

namespace UsbSharp;

// 只编入实验导出的库。单个消费者按顺序发送 GET_VERSION，每个应答对应一行。
internal sealed class QueryTimes
{
    internal static QueryTimes Current = null!;
    internal long Claim, WriteStart, WriteEnd, AwaitCheck, Register, Resume, Consumer, Returned;
    internal long PublishStart, PublishEnd, LockStart, LockAcquired;
    internal bool Ready, InlineBlock;

    internal static QueryTimes Publishing(bool inline = false)
    {
        var row = Volatile.Read(ref Current);
        row.InlineBlock = inline;
        row.PublishStart = Stopwatch.GetTimestamp();
        return row;
    }
}
