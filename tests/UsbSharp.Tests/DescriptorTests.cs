using Microsoft.Win32.SafeHandles;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using UsbSharp;

internal static unsafe class DescriptorTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Descriptors: 传递类型、索引、语言并保留实际长度", RawArguments),
        ("Descriptors: 空缓冲区在进入 native 前被拒绝", EmptyBuffer),
        ("Descriptors: 原生失败保留操作和错误码", NativeFailure),
        ("Descriptors: 拒绝超过接收缓冲区的原生字节数", OversizedCount),
        ("Descriptors: 原始读取允许成功返回零字节", ZeroCount),
        ("Descriptors: 一次读取完整配置且区分索引与配置值", ReadConfiguration),
        ("Descriptors: 拒绝缺失或截断的配置头", TruncatedHeader),
        ("Descriptors: 拒绝错误的配置头类型和长度", InvalidHeader),
        ("Descriptors: 校验 wTotalLength 与实际长度一致", WrongTotalLength),
        ("Descriptors: 拒绝零长度、单字节或越界的子描述符", InvalidChildLength),
        ("Descriptors: 拒绝截断的接口、端点和关联描述符", TruncatedKnown),
        ("Descriptors: 保留未知类型和扩展端点描述符", UnknownAndExtended),
        ("Descriptors: 拒绝缺少 TLV 头的尾部字节", TrailingByte),
        ("Descriptors: 完整配置支持 USHORT 长度上限", MaximumConfiguration),
        ("Descriptors: 返回数组独立于池、后续读取和会话", SnapshotOwnership),
        ("Descriptors: 关闭后读取在进入 native 前被拒绝", Disposed),
        ("Descriptors: Dispose 等待描述符读取结束", DisposeDuringRead),
    ];

    private static void RawArguments()
    {
        using var fake = new FakeRead
        {
            ExpectedType = 3, ExpectedIndex = 7, ExpectedLanguage = 0x0409,
            Data = [4, 3, 0x41, 0]
        };
        Span<byte> buffer = stackalloc byte[32];
        buffer.Fill(0xcc);
        int count = fake.Read(buffer);
        Check.Equal(4, count);
        Check.True(buffer[..count].SequenceEqual(fake.Data));
        Check.Equal((byte)0xcc, buffer[count]);
        Check.Equal(1, fake.Calls);
    }

    private static void EmptyBuffer()
    {
        using var fake = new FakeRead();
        Check.Throws<ArgumentException>(() => fake.Read(Array.Empty<byte>()));
        Check.Equal(0, fake.Calls);
    }

    private static void NativeFailure()
    {
        using var fake = new FakeRead { Error = 5, ReportedCount = uint.MaxValue };
        var error = Check.Throws<UsbException>(() => fake.Read(new byte[32]));
        Check.Equal("WinUsb_GetDescriptor", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.True(error.PipeId is null);
        Check.True(!fake.File.IsClosed && !fake.Device.IsDisposed);
    }

    private static void OversizedCount()
    {
        foreach (uint count in new uint[] { 33, uint.MaxValue })
        {
            using var fake = new FakeRead { ReportedCount = count };
            Check.Throws<InvalidDataException>(() => fake.Read(new byte[32]));
        }
    }

    private static void ZeroCount()
    {
        using var fake = new FakeRead { Data = [], ReportedCount = 0 };
        Check.Equal(0, fake.Read(new byte[32]));
    }

    private static void ReadConfiguration()
    {
        using var fake = new FakeRead { ExpectedIndex = 5 };
        byte[] result = fake.ReadConfiguration();
        Check.True(result.AsSpan().SequenceEqual(fake.Data));
        Check.Equal((byte)7, result[5]); // bConfigurationValue 不是用于请求的索引 5。
        Check.Equal(1, fake.Calls);
        Check.Equal((uint)ushort.MaxValue, fake.BufferLength);
    }

    private static void TruncatedHeader()
    {
        for (int length = 0; length < 9; length++)
        {
            using var fake = new FakeRead();
            fake.Data = fake.Data[..length];
            Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
        }
    }

    private static void InvalidHeader()
    {
        foreach ((int Offset, byte Value) change in new[] { (0, (byte)8), (0, (byte)0), (1, (byte)1) })
        {
            using var fake = new FakeRead();
            fake.Data[change.Offset] = change.Value;
            Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
        }
    }

    private static void WrongTotalLength()
    {
        foreach (ushort length in new ushort[] { 0, 8, 24, 26, ushort.MaxValue })
        {
            using var fake = new FakeRead();
            BinaryPrimitives.WriteUInt16LittleEndian(fake.Data.AsSpan(2), length);
            Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
        }
    }

    private static void InvalidChildLength()
    {
        foreach (byte length in new byte[] { 0, 1, 255 })
        {
            using var fake = new FakeRead();
            fake.Data[9] = length;
            Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
        }
    }

    private static void TruncatedKnown()
    {
        foreach ((byte Type, int Length) item in new[] { ((byte)4, 8), ((byte)5, 6), ((byte)11, 7) })
        {
            byte[] child = new byte[item.Length];
            child[0] = (byte)item.Length;
            child[1] = item.Type;
            using var fake = new FakeRead { Data = Configuration(child) };
            Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
        }
    }

    private static void UnknownAndExtended()
    {
        using var fake = new FakeRead
        {
            Data = Configuration([4, 0x99, 0xaa, 0xbb], [9, 5, 0x81, 1, 0, 2, 1, 0, 0])
        };
        Check.True(fake.ReadConfiguration().AsSpan().SequenceEqual(fake.Data));
    }

    private static void TrailingByte()
    {
        using var fake = new FakeRead { Data = Configuration([0xff]) };
        Check.Throws<InvalidDataException>(() => fake.ReadConfiguration());
    }

    private static void MaximumConfiguration()
    {
        byte[] data = new byte[ushort.MaxValue];
        Configuration().CopyTo(data, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), ushort.MaxValue);
        for (int offset = 9; offset < data.Length; offset += 2)
        {
            data[offset] = 2;
            data[offset + 1] = 0x99;
        }
        using var fake = new FakeRead { Data = data };
        Check.Equal(ushort.MaxValue, fake.ReadConfiguration().Length);
        Check.Equal(1, fake.Calls);
    }

    private static void SnapshotOwnership()
    {
        using var fake = new FakeRead();
        byte[] first = fake.ReadConfiguration();
        byte[] second = fake.ReadConfiguration();
        first[5] = 99;
        fake.Data[5] = 8;
        fake.Device.Dispose();
        Check.Equal((byte)7, second[5]);
        Check.Equal(25, second.Length);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void Disposed()
    {
        using var fake = new FakeRead();
        fake.Device.Dispose();
        Check.Throws<ObjectDisposedException>(() => fake.Device.ReadDescriptor(1, 0, 0, new byte[18]));
        Check.Throws<ObjectDisposedException>(() => fake.Device.ReadConfigurationDescriptor());
        Check.Throws<ObjectDisposedException>(() => fake.ReadConfiguration());
        Check.Equal(0, fake.Calls);
    }

    private static void DisposeDuringRead()
    {
        using var fake = new FakeRead();
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        using var disposeStarted = new ManualResetEventSlim();
        fake.BeforeReturn = () =>
        {
            entered.Set();
            Check.True(resume.Wait(TimeSpan.FromSeconds(5)), "测试未放行描述符读取。");
            Check.True(!fake.File.IsClosed && fake.FreeCalls == 0, "读取期间句柄已释放。");
        };

        Task<byte[]> read = Task.Run(() => fake.ReadConfiguration());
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
            Check.True(!dispose.Wait(TimeSpan.FromMilliseconds(100)), "读取结束前 Dispose 已返回。");
        }
        finally
        {
            resume.Set();
            read.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            dispose?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        Check.Equal(25, read.Result.Length);
        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static byte[] Configuration(params byte[][] children)
    {
        byte[] data = new byte[9 + children.Sum(child => child.Length)];
        data[0] = 9;
        data[1] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), checked((ushort)data.Length));
        data[5] = 7;
        data[7] = 0x80;
        int offset = 9;
        foreach (byte[] child in children)
        {
            child.CopyTo(data, offset);
            offset += child.Length;
        }
        return data;
    }

    private sealed class FakeRead : IDisposable
    {
        internal readonly SafeFileHandle File = new(123, ownsHandle: false);
        internal readonly UsbDevice Device;
        internal byte[] Data = Configuration([9, 4, 0, 0, 1, 0xff, 0, 0, 0], [7, 5, 0x81, 2, 0, 2, 0]);
        internal byte ExpectedType = 2, ExpectedIndex;
        internal ushort ExpectedLanguage;
        internal int? Error;
        internal uint? ReportedCount;
        internal uint BufferLength;
        internal int Calls, FreeCalls;
        internal Action? BeforeReturn;

        internal FakeRead()
        {
            Device = UsbDevice.OpenCore("descriptor-test", _ => File, Initialize, _ =>
            {
                Interlocked.Increment(ref FreeCalls);
                return true;
            });
        }

        internal int Read(Span<byte> buffer) => Device.ReadDescriptorCore(
            ExpectedType, ExpectedIndex, ExpectedLanguage, buffer, ReadNative);

        internal byte[] ReadConfiguration() => Device.ReadConfigurationDescriptorCore(ExpectedIndex, ReadNative);

        private static bool Initialize(SafeFileHandle file, out nint handle)
        {
            handle = 456;
            return true;
        }

        private bool ReadNative(nint handle, byte type, byte index, ushort language,
            byte* buffer, uint length, out uint transferred)
        {
            Check.Equal((nint)456, handle);
            Check.Equal(ExpectedType, type);
            Check.Equal(ExpectedIndex, index);
            Check.Equal(ExpectedLanguage, language);
            Check.True(!File.IsClosed && buffer != null);
            Calls++;
            BufferLength = length;
            BeforeReturn?.Invoke();
            transferred = ReportedCount ?? (uint)Data.Length;
            if (Error is null)
            {
                Check.True(Data.Length <= length);
                Data.AsSpan().CopyTo(new Span<byte>(buffer, checked((int)length)));
            }
            Marshal.SetLastPInvokeError(Error ?? 5);
            return Error is null;
        }

        public void Dispose() => Device.Dispose();
    }
}
