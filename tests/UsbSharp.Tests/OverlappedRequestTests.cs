using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;
using UsbSharp.Transfers;

internal static unsafe class OverlappedRequestTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("AsyncRequest: OVERLAPPED 清零并使用独立未触发事件", Layout),
        ("AsyncRequest: 固定切片且仅写入指定范围", SlicedBuffer),
        ("AsyncRequest: 无效 Pin 地址回滚固定资源", InvalidPin),
        ("AsyncRequest: 挂起期间压缩 GC 不改变地址", PinAcrossGc),
        ("AsyncRequest: 空缓冲区使用有效地址和零长度", EmptyBuffer),
        ("AsyncRequest: 立即完成也查询最终字节数", ImmediateCompletion),
        ("AsyncRequest: 投递失败保留操作端点和错误码", SubmitFailure),
        ("AsyncRequest: 投递抛异常回收未提交资源", SubmitException),
        ("AsyncRequest: 完成失败在查询后释放资源", CompletionFailure),
        ("AsyncRequest: 未完成码不完成 Task 也不释放", Incomplete),
        ("AsyncRequest: 查询抛异常仍保留在途资源", QueryException),
        ("AsyncRequest: 拒绝超过缓冲区的完成长度", OversizedCount),
        ("AsyncRequest: 支持零字节和短传输", ShortCompletion),
        ("AsyncRequest: 未提交即可释放且重复释放幂等", DisposeBeforeStart),
        ("AsyncRequest: 在途 Dispose 被拒绝且资源仍有效", DisposePending),
        ("AsyncRequest: 每个请求只能提交一次", RepeatedStart),
        ("AsyncRequest: 未提交时拒绝查询完成", CompleteBeforeStart),
        ("AsyncRequest: 并发重复完成只查询和释放一次", DuplicateCompletion),
        ("AsyncRequest: 完成与 Dispose 竞争不重复释放", ConcurrentDispose),
        ("AsyncRequest: 完成通知不能早于提交返回释放内存", CompletionDuringSubmit),
        ("AsyncRequest: 同线程重入通知不查询或释放", ReentrantCompletion),
        ("AsyncRequest: Unpin 异常仍关闭事件并完成 Task", UnpinException),
        ("System: 真实异步文件读取验证 OVERLAPPED 与事件", SystemFileRead),
    ];

    private static void Layout()
    {
        using var first = new FakeIo();
        using var second = new FakeIo();
        first.Start();
        second.Start();
        Check.True(first.EventHandle != second.EventHandle);
        Check.True(!first.Request.CompletionEvent.WaitOne(0));
        Check.True(first.Overlapped->InternalLow == 0 && first.Overlapped->InternalHigh == 0);
        Check.Equal(0, first.Overlapped->OffsetLow);
        Check.Equal(0, first.Overlapped->OffsetHigh);
        Check.Equal(first.EventHandle | 1, first.Overlapped->EventHandle);
    }

    private static void SlicedBuffer()
    {
        using var fake = new FakeIo();
        fake.Start();
        Check.Equal(4, fake.Memory.PinIndex);
        fake.Complete();
        Check.Equal(3, fake.Result());
        Span<byte> buffer = fake.Memory.GetSpan();
        Check.True(buffer[..4].IndexOfAnyExcept((byte)0xcc) < 0);
        Check.True(buffer.Slice(4, 3).SequenceEqual(fake.Data));
        Check.True(buffer[7..].IndexOfAnyExcept((byte)0xcc) < 0);
        fake.CheckReleased();
    }

    private static void InvalidPin()
    {
        using var memory = new CountingMemory(16) { NullPointer = true };
        Check.Throws<InvalidOperationException>(() => new OverlappedRequest(memory.Memory, "WinUsb_ReadPipe"));
        Check.Equal(1, memory.PinCalls);
        Check.Equal(1, memory.UnpinCalls);
    }

    private static void PinAcrossGc()
    {
        byte[] buffer = new byte[32];
        using var request = new OverlappedRequest(buffer.AsMemory(3, 16), "WinUsb_ReadPipe", 0x81);
        nint captured = 0;
        request.Start((byte* data, uint length, NativeOverlapped* overlapped) =>
        {
            captured = (nint)data;
            Marshal.SetLastPInvokeError(NativeConstants.ERROR_IO_PENDING);
            return false;
        }, SuccessfulQuery);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        fixed (byte* current = buffer)
            Check.Equal((nint)(current + 3), captured);
        new Span<byte>((void*)captured, 16).Fill(0x42);
        Check.Equal((byte)0x42, buffer[3]);
        Check.True(!request.Completion.IsCompleted);
        Check.True(request.TryComplete(SuccessfulQuery));
        Check.Equal(0, request.Completion.GetAwaiter().GetResult());
    }

    private static void EmptyBuffer()
    {
        using var fake = new FakeIo(length: 0) { Data = [] };
        fake.Start();
        Check.True(fake.Buffer != null);
        Check.Equal((uint)0, fake.BufferLength);
        fake.Complete();
        Check.Equal(0, fake.Result());
        fake.CheckReleased();
    }

    private static void ImmediateCompletion()
    {
        using var fake = new FakeIo { SubmitSuccess = true, CompletionError = null };
        Task<int> task = fake.Start();
        Check.True(task.IsCompletedSuccessfully);
        Check.Equal(3, fake.Result());
        Check.Equal(1, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void SubmitFailure()
    {
        using var fake = new FakeIo { SubmitError = 5 };
        fake.Start();
        var error = Check.Throws<UsbException>(() => fake.Result());
        Check.Equal("WinUsb_ReadPipe", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.Equal((byte?)0x81, error.PipeId);
        Check.Equal(0, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void SubmitException()
    {
        using var fake = new FakeIo { ThrowSubmit = true };
        fake.Start();
        Check.Throws<InvalidOperationException>(() => fake.Result());
        fake.CheckReleased();
    }

    private static void CompletionFailure()
    {
        foreach (int code in new[] { 5, 995, 1167 })
        {
            using var fake = new FakeIo();
            fake.Start();
            fake.CompletionError = code;
            fake.ReportedCount = uint.MaxValue;
            Check.True(fake.Request.TryComplete(fake.Query));
            var error = Check.Throws<UsbException>(() => fake.Result());
            Check.Equal("WinUsb_GetOverlappedResult", error.Operation);
            Check.Equal(code, error.NativeErrorCode);
            Check.Equal((byte?)0x81, error.PipeId);
            fake.CheckReleased();
        }
    }

    private static void Incomplete()
    {
        using var fake = new FakeIo();
        fake.Start();
        foreach (int code in new[] { 996, 997 })
        {
            fake.CompletionError = code;
            fake.ReportedCount = uint.MaxValue;
            Check.True(!fake.Request.TryComplete(fake.Query));
            Check.True(!fake.Request.Completion.IsCompleted);
            Check.Equal(0, fake.Memory.UnpinCalls);
            Check.True(!fake.Request.CompletionEvent.SafeWaitHandle.IsClosed);
        }
        fake.ReportedCount = null;
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void QueryException()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.ThrowQuery = true;
        Check.Throws<InvalidOperationException>(() => fake.Request.TryComplete(fake.Query));
        Check.True(!fake.Request.Completion.IsCompleted);
        Check.Equal(0, fake.Memory.UnpinCalls);
        Check.Throws<InvalidOperationException>(() => fake.Request.Dispose());
        fake.ThrowQuery = false;
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void OversizedCount()
    {
        foreach (uint count in new uint[] { 17, uint.MaxValue })
        {
            using var fake = new FakeIo { ReportedCount = count };
            fake.Start();
            fake.Complete();
            Check.Throws<InvalidDataException>(() => fake.Result());
            fake.CheckReleased();
        }
    }

    private static void ShortCompletion()
    {
        foreach (int count in new[] { 0, 2 })
        {
            using var fake = new FakeIo { Data = new byte[count] };
            fake.Start();
            fake.Complete();
            Check.Equal(count, fake.Result());
            fake.CheckReleased();
        }
    }

    private static void DisposeBeforeStart()
    {
        using var fake = new FakeIo();
        fake.Request.Dispose();
        fake.Request.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Result());
        Check.Throws<InvalidOperationException>(() => fake.Start());
        fake.CheckReleased();
    }

    private static void DisposePending()
    {
        using var fake = new FakeIo();
        fake.Start();
        Check.Throws<InvalidOperationException>(() => fake.Request.Dispose());
        Check.Equal(0, fake.Memory.UnpinCalls);
        Check.True(Kernel32Native.SetEvent(fake.EventHandle));
        Check.True(fake.Request.CompletionEvent.WaitOne(0));
        fake.Complete();
        Check.Equal(3, fake.Result());
        fake.CheckReleased();
    }

    private static void RepeatedStart()
    {
        using var fake = new FakeIo();
        fake.Start();
        Check.Throws<InvalidOperationException>(() => fake.Start());
        fake.Complete();
        Check.Throws<InvalidOperationException>(() => fake.Start());
        Check.Equal(1, fake.SubmitCalls);
        fake.CheckReleased();
    }

    private static void CompleteBeforeStart()
    {
        using var fake = new FakeIo();
        Check.Throws<InvalidOperationException>(() => fake.Request.TryComplete(fake.Query));
        Check.Equal(0, fake.QueryCalls);
        Check.Equal(0, fake.Memory.UnpinCalls);
    }

    private static void DuplicateCompletion()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.CompletionError = null;
        Parallel.For(0, 32, _ => Check.True(fake.Request.TryComplete(fake.Query)));
        Check.Equal(1, fake.QueryCalls);
        Check.Equal(3, fake.Result());
        fake.CheckReleased();
    }

    private static void ConcurrentDispose()
    {
        using var fake = new FakeIo();
        fake.Start();
        fake.CompletionError = null;
        Parallel.For(0, 32, index =>
        {
            if (index % 2 == 0) fake.Request.TryComplete(fake.Query);
            else
            {
                try { fake.Request.Dispose(); }
                catch (InvalidOperationException) { } // 尚未确认完成时必须拒绝释放。
            }
        });
        Check.Equal(1, fake.QueryCalls);
        fake.CheckReleased();
    }

    private static void CompletionDuringSubmit()
    {
        using var fake = new FakeIo { CompletionError = null };
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var notificationStarted = new ManualResetEventSlim();
        fake.BeforeSubmitReturn = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)));
            Check.Equal(0, fake.Memory.UnpinCalls);
        };
        Task submit = Task.Run(() => { fake.Start(); });
        Task? notification = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            notification = Task.Factory.StartNew(() =>
            {
                notificationStarted.Set();
                fake.Request.TryComplete(fake.Query);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check.True(notificationStarted.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!notification.Wait(TimeSpan.FromMilliseconds(100)));
            Check.True(!fake.Request.Completion.IsCompleted);
        }
        finally
        {
            resume.Set();
            try { submit.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            finally { notification?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        }
        Check.Equal(3, fake.Result());
        fake.CheckReleased();
    }

    private static void ReentrantCompletion()
    {
        using var fake = new FakeIo();
        fake.BeforeSubmitReturn = () =>
        {
            Check.True(!fake.Request.TryComplete(fake.Query));
            Check.Equal(0, fake.QueryCalls);
            Check.Equal(0, fake.Memory.UnpinCalls);
        };
        fake.Start();
        fake.Complete();
        Check.Equal(3, fake.Result());
    }

    private static void UnpinException()
    {
        using var fake = new FakeIo();
        fake.Memory.ThrowUnpin = true;
        fake.Start();
        fake.Complete();
        Check.Throws<InvalidOperationException>(() => fake.Result());
        fake.CheckReleased();
    }

    private static void SystemFileRead()
    {
        string path = Path.GetTempFileName();
        try
        {
            byte[] expected = [1, 2, 3, 4, 5, 6, 7, 8];
            File.WriteAllBytes(path, expected);
            using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, FileOptions.Asynchronous);
            byte[] buffer = new byte[expected.Length];
            using var request = new OverlappedRequest(buffer, "ReadFile");
            bool Query(NativeOverlapped* overlapped, out uint count) =>
                FileIo.GetOverlappedResult(file, overlapped, out count, false);
            Task<int> task = request.Start((data, length, overlapped) =>
                FileIo.ReadFile(file, data, length, null, overlapped), Query);
            if (!task.IsCompleted)
            {
                Check.True(request.CompletionEvent.WaitOne(TimeSpan.FromSeconds(5)));
                Check.True(request.TryComplete(Query));
            }
            Check.Equal(expected.Length, task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            Check.True(buffer.AsSpan().SequenceEqual(expected));
            Check.True(request.CompletionEvent.SafeWaitHandle.IsClosed);
        }
        finally { File.Delete(path); }
    }

    private static bool SuccessfulQuery(NativeOverlapped* overlapped, out uint count)
    {
        count = 0;
        return true;
    }

    private sealed class FakeIo : IDisposable
    {
        internal readonly CountingMemory Memory;
        internal readonly OverlappedRequest Request;
        internal readonly SafeWaitHandle Event;
        internal nint EventHandle;
        internal byte* Buffer;
        internal NativeOverlapped* Overlapped;
        internal uint BufferLength;
        internal byte[] Data = [0x11, 0x22, 0x33];
        internal bool SubmitSuccess, ThrowSubmit, ThrowQuery;
        internal int SubmitError = 997;
        internal int? CompletionError = 996;
        internal uint? ReportedCount;
        internal int SubmitCalls, QueryCalls;
        internal Action? BeforeSubmitReturn;

        internal FakeIo(int length = 16)
        {
            Memory = new CountingMemory(length + 8);
            Request = new OverlappedRequest(Memory.Memory.Slice(4, length), "WinUsb_ReadPipe", 0x81);
            Event = Request.CompletionEvent.SafeWaitHandle;
        }

        internal Task<int> Start() => Request.Start(Submit, Query);
        internal int Result() => Request.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        internal void Complete() { CompletionError = null; Check.True(Request.TryComplete(Query)); }

        private bool Submit(byte* data, uint length, NativeOverlapped* overlapped)
        {
            SubmitCalls++;
            if (ThrowSubmit) throw new InvalidOperationException("投递入口异常。");
            Buffer = data;
            BufferLength = length;
            Overlapped = overlapped;
            EventHandle = overlapped->EventHandle & ~((nint)1);
            BeforeSubmitReturn?.Invoke();
            Marshal.SetLastPInvokeError(SubmitSuccess ? 5 : SubmitError);
            return SubmitSuccess;
        }

        internal bool Query(NativeOverlapped* overlapped, out uint count)
        {
            QueryCalls++;
            Check.True(overlapped == Overlapped && Memory.UnpinCalls == 0 && !Event.IsClosed);
            if (ThrowQuery) throw new InvalidOperationException("查询入口异常。");
            if (CompletionError is null) Data.AsSpan().CopyTo(new Span<byte>(Buffer, (int)BufferLength));
            count = ReportedCount ?? (uint)Data.Length;
            Marshal.SetLastPInvokeError(CompletionError ?? 5);
            return CompletionError is null;
        }

        internal void CheckReleased()
        {
            Check.Equal(1, Memory.PinCalls);
            Check.Equal(1, Memory.UnpinCalls);
            Check.True(Event.IsClosed && Request.Completion.IsCompleted);
        }

        public void Dispose()
        {
            // 模拟驱动由此测试独占；失败清理时允许它报告终态，避免遗留测试用的固定内存。
            if (SubmitCalls != 0 && !Request.Completion.IsCompleted)
            {
                ThrowQuery = false;
                CompletionError = null;
                Request.TryComplete(Query);
            }
            Request.Dispose();
            _ = Request.Completion.Exception;
            ((IDisposable)Memory).Dispose();
        }
    }

    private sealed class CountingMemory(int length) : MemoryManager<byte>
    {
        private readonly byte[] _data = Enumerable.Repeat((byte)0xcc, length).ToArray();
        private GCHandle _root;
        internal int PinCalls, UnpinCalls, PinIndex;
        internal bool ThrowUnpin, NullPointer;

        public override Span<byte> GetSpan() => _data;
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            PinCalls++;
            PinIndex = elementIndex;
            _root = GCHandle.Alloc(_data, GCHandleType.Pinned);
            byte* data = (byte*)_root.AddrOfPinnedObject() + elementIndex;
            return new MemoryHandle(NullPointer ? null : data, default, this);
        }
        public override void Unpin()
        {
            UnpinCalls++;
            _root.Free();
            if (ThrowUnpin) throw new InvalidOperationException("Unpin 异常。");
        }
        protected override void Dispose(bool disposing) => Check.True(!_root.IsAllocated);
    }

    private static class FileIo
    {
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ReadFile(SafeFileHandle file, byte* buffer, uint length,
            uint* transferred, NativeOverlapped* overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetOverlappedResult(SafeFileHandle file, NativeOverlapped* overlapped,
            out uint transferred, [MarshalAs(UnmanagedType.Bool)] bool wait);
    }
}
