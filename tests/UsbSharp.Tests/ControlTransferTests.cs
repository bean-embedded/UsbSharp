using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static unsafe class ControlTransferTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Control: IN 传递 setup 并返回实际接收长度", Receive),
        ("Control: OUT 原样发送调用方的数据", Send),
        ("Control: 切片只访问指定缓冲区范围", BufferSlice),
        ("Control: 零数据阶段支持 IN 和 OUT", NoData),
        ("Control: 成功零字节不使用旧错误码", ZeroCount),
        ("Control: 接受 4096 字节边界", MaximumBuffer),
        ("Control: 超过 4096 在进入 native 前拒绝", OversizedBuffer),
        ("Control: 原生失败保留操作和错误码", NativeFailure),
        ("Control: OUT 也返回实际完成长度", ShortSend),
        ("Control: 拒绝超过缓冲区的原生字节数", OversizedCount),
        ("Control: 零数据阶段拒绝非零完成长度", NoDataInvalidCount),
        ("Control: 保留请求字段并使用当前接口句柄", RequestFields),
        ("Control: 关闭后在进入 native 前拒绝", Disposed),
        ("Control: Dispose 等待同步传输结束", DisposeDuringTransfer),
        ("Control: 失败返回后仍允许 Dispose 释放", DisposeDuringFailure),
    ];

    private static void Receive()
    {
        using var fake = new FakeTransfer();
        Span<byte> buffer = stackalloc byte[16];
        buffer.Fill(0xcc);
        int count = fake.Transfer(buffer);
        Check.Equal(fake.Data.Length, count);
        Check.True(buffer[..count].SequenceEqual(fake.Data));
        Check.True(buffer[count..].IndexOfAnyExcept((byte)0xcc) < 0);
        Check.Equal(1, fake.Calls);
        Check.Equal((ushort)buffer.Length, fake.Setup.Length);
        Check.Equal((uint)buffer.Length, fake.BufferLength);
    }

    private static void Send()
    {
        using var fake = new FakeTransfer { RequestType = 0x40 };
        byte[] buffer = [1, 2, 3, 4, 5];
        fake.Data = buffer.ToArray();
        Check.Equal(buffer.Length, fake.Transfer(buffer));
        Check.True(buffer.AsSpan().SequenceEqual(fake.Data));
    }

    private static void BufferSlice()
    {
        using var fake = new FakeTransfer();
        byte[] buffer = Enumerable.Repeat((byte)0xcc, 12).ToArray();
        Check.Equal(3, fake.Transfer(buffer.AsSpan(4, 3)));
        Check.True(buffer.AsSpan(0, 4).IndexOfAnyExcept((byte)0xcc) < 0);
        Check.True(buffer.AsSpan(4, 3).SequenceEqual(fake.Data));
        Check.True(buffer.AsSpan(7).IndexOfAnyExcept((byte)0xcc) < 0);
        fake.RequestType = 0x40;
        Check.Equal(3, fake.Transfer(buffer.AsSpan(4, 3)));
    }

    private static void NoData()
    {
        foreach (byte requestType in new byte[] { 0x40, 0xc0 })
        {
            using var fake = new FakeTransfer { RequestType = requestType, Data = [] };
            Check.Equal(0, fake.Transfer(Span<byte>.Empty));
            Check.Equal(0, fake.Transfer(new byte[4].AsSpan(2, 0)));
            Check.Equal((ushort)0, fake.Setup.Length);
            Check.Equal((uint)0, fake.BufferLength);
            Check.Equal(2, fake.Calls);
        }
    }

    private static void ZeroCount()
    {
        foreach (byte requestType in new byte[] { 0x40, 0xc0 })
        {
            using var fake = new FakeTransfer
            {
                RequestType = requestType, Data = [], ReportedCount = 0
            };
            Check.Equal(0, fake.Transfer(new byte[32]));
        }
    }

    private static void MaximumBuffer()
    {
        foreach (byte requestType in new byte[] { 0x40, 0xc0 })
        {
            using var fake = new FakeTransfer
            {
                RequestType = requestType,
                Data = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray()
            };
            byte[] buffer = requestType == 0x40 ? fake.Data.ToArray() : new byte[4096];
            Check.Equal(4096, fake.Transfer(buffer));
            Check.Equal((ushort)4096, fake.Setup.Length);
            Check.True(buffer.AsSpan().SequenceEqual(fake.Data));
        }
    }

    private static void OversizedBuffer()
    {
        foreach (int length in new[] { 4097, 65536 })
        {
            using var fake = new FakeTransfer();
            var error = Check.Throws<ArgumentOutOfRangeException>(() => fake.Transfer(new byte[length]));
            Check.Equal("buffer", error.ParamName);
            Check.Equal(0, fake.Calls);
        }
    }

    private static void NativeFailure()
    {
        // 同步入口收到 ERROR_IO_PENDING 也保留为错误，不伪装成已经完成。
        foreach (int code in new[] { 5, 995, 997, 121 })
        {
            using var fake = new FakeTransfer { Error = code, ReportedCount = uint.MaxValue };
            var error = Check.Throws<UsbException>(() => fake.Transfer(new byte[16]));
            Check.Equal("WinUsb_ControlTransfer", error.Operation);
            Check.Equal(code, error.NativeErrorCode);
            Check.True(error.PipeId is null);
            Check.Equal(code, ((System.ComponentModel.Win32Exception)error.InnerException!).NativeErrorCode);
            Check.True(!fake.File.IsClosed && !fake.Device.IsDisposed);
            fake.Error = null;
            fake.ReportedCount = null;
            Check.Equal(3, fake.Transfer(new byte[16]));
        }
    }

    private static void ShortSend()
    {
        using var fake = new FakeTransfer { RequestType = 0x40, ReportedCount = 2 };
        Check.Equal(2, fake.Transfer(fake.Data.ToArray()));
    }

    private static void OversizedCount()
    {
        foreach (byte requestType in new byte[] { 0x40, 0xc0 })
        foreach (uint count in new uint[] { 4, uint.MaxValue })
        {
            using var fake = new FakeTransfer { RequestType = requestType, ReportedCount = count };
            Check.Throws<InvalidDataException>(() => fake.Transfer(fake.Data.ToArray()));
        }
    }

    private static void NoDataInvalidCount()
    {
        using var fake = new FakeTransfer { Data = [], ReportedCount = 1 };
        Check.Throws<InvalidDataException>(() => fake.Transfer(Array.Empty<byte>()));
    }

    private static void RequestFields()
    {
        // device/interface/endpoint recipient；wIndex 由调用方按协议提供，封装不擅自重写。
        foreach (byte type in new byte[] { 0x00, 0x80, 0x21, 0xa1, 0x42, 0xc2 })
        {
            using var fake = new FakeTransfer { RequestType = type, Data = [] };
            Check.Equal(0, fake.Transfer(Span<byte>.Empty));
            Check.Equal(type, fake.Setup.RequestType);
            Check.Equal(fake.Request, fake.Setup.Request);
            Check.Equal(fake.Value, fake.Setup.Value);
            Check.Equal(fake.Index, fake.Setup.Index);
        }
    }

    private static void Disposed()
    {
        using var fake = new FakeTransfer();
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Transfer(new byte[16]));
        Check.Throws<ObjectDisposedException>(() => fake.Device.ControlTransfer(0x80, 0, 0, 0, new byte[2]));
        Check.Equal(0, fake.Calls);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void DisposeDuringTransfer() => DisposeDuringCall(fail: false);

    private static void DisposeDuringFailure() => DisposeDuringCall(fail: true);

    private static void DisposeDuringCall(bool fail)
    {
        using var fake = new FakeTransfer { Error = fail ? 5 : null };
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var disposeStarted = new ManualResetEventSlim();
        fake.BeforeReturn = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)), "测试未放行控制传输。");
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0, "传输期间句柄已释放。");
        };

        Task transfer = Task.Run(() =>
        {
            if (fail)
                Check.Equal(5, Check.Throws<UsbException>(() => fake.Transfer(new byte[16])).NativeErrorCode);
            else
                Check.Equal(3, fake.Transfer(new byte[16]));
        });
        Task? dispose = null;
        try
        {
            Check.True(entered.Wait(TimeSpan.FromSeconds(5)));
            dispose = Task.Factory.StartNew(() =>
            {
                disposeStarted.Set();
                fake.Device.Dispose();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Check.True(disposeStarted.Wait(TimeSpan.FromSeconds(5)));
            Check.True(!dispose.Wait(TimeSpan.FromMilliseconds(100)), "传输结束前 Dispose 已返回。");
        }
        finally
        {
            resume.Set();
            try { transfer.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            finally { dispose?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
        }
        Check.True(fake.File.IsClosed && fake.Device.IsDisposed);
        Check.Equal(1, fake.FreeCalls);
        Check.Throws<ObjectDisposedException>(() => fake.Transfer(new byte[16]));
        Check.Equal(1, fake.Calls);
    }

    private sealed class FakeTransfer : IDisposable
    {
        internal readonly SafeFileHandle File = new(123, ownsHandle: false);
        internal readonly UsbDevice Device;
        internal byte RequestType = 0xc0, Request = 0x91;
        internal ushort Value = 0x1234, Index = 0xabcd;
        internal byte[] Data = [0x10, 0x20, 0x30];
        internal WinUsbSetupPacket Setup;
        internal uint BufferLength;
        internal uint? ReportedCount;
        internal int? Error;
        internal int Calls, FreeCalls;
        internal Action? BeforeReturn;

        internal FakeTransfer()
        {
            Device = UsbDevice.OpenCore("control-test", _ => File, Initialize, _ =>
            {
                Interlocked.Increment(ref FreeCalls);
                return true;
            });
        }

        internal int Transfer(Span<byte> buffer) => Device.ControlTransferCore(
            RequestType, Request, Value, Index, buffer, TransferNative);

        private static bool Initialize(SafeFileHandle file, out nint handle)
        {
            handle = 456;
            return true;
        }

        private bool TransferNative(nint handle, WinUsbSetupPacket setup, byte* buffer,
            uint length, uint* transferred, NativeOverlapped* overlapped)
        {
            Check.Equal((nint)456, handle);
            Check.True(!File.IsClosed && overlapped == null && transferred != null);
            Check.True(length == 0 ? buffer == null : buffer != null);
            Check.Equal((uint)setup.Length, length);
            Setup = setup;
            BufferLength = length;
            Calls++;
            BeforeReturn?.Invoke();
            if (Error is null)
            {
                var span = new Span<byte>(buffer, checked((int)length));
                if ((setup.RequestType & 0x80) != 0)
                    Data.AsSpan().CopyTo(span);
                else
                    Check.True(span[..Data.Length].SequenceEqual(Data));
            }
            *transferred = ReportedCount ?? (uint)Data.Length;
            Marshal.SetLastPInvokeError(Error ?? 5); // 成功时故意留下旧错误，必须忽略。
            return Error is null;
        }

        public void Dispose() => Device.Dispose();
    }
}
