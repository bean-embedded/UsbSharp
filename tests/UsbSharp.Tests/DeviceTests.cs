using Microsoft.Win32.SafeHandles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using UsbSharp;
using UsbSharp.Interop;

internal static class DeviceTests
{
    internal static readonly (string Name, Action Run)[] Cases =
    [
        ("Open: 无效路径在调用 native 前被拒绝", InvalidPath),
        ("Open: 文件打开失败不初始化且释放无效句柄对象", FileFailure),
        ("Open: 初始化失败关闭文件并忽略无效输出", InitializeFailure),
        ("Open: 初始化抛异常仍关闭文件", InitializeException),
        ("Open: 拒绝成功但为空的接口句柄", EmptyInterface),
        ("Open: 成功后转交资源所有权且忽略残留错误码", Ownership),
        ("Dispose: 先 Free 后关闭文件且重复调用幂等", DisposeOrder),
        ("Dispose: 并发关闭只释放一次", ConcurrentDispose),
        ("Dispose: Free 返回失败仍关闭文件", FreeFailure),
        ("Dispose: Free 抛异常仍关闭文件", FreeException),
        ("Finalizer: 忘记 Dispose 时仍回收两个资源", Finalizer),
        ("System: 不存在的路径保留 CreateFile 错误上下文", SystemMissingFile),
        ("System: 普通文件初始化失败后真实句柄被关闭", SystemInitializeFailure),
    ];

    private static void InvalidPath()
    {
        Check.Throws<ArgumentNullException>(() => UsbDevice.Open(null!));
        Check.Throws<ArgumentException>(() => UsbDevice.Open(""));
        Check.Throws<ArgumentException>(() => UsbDevice.Open("  "));
    }

    private static void FileFailure()
    {
        var fake = new FakeDevice { FileHandle = -1 };
        var error = Check.Throws<UsbException>(() => fake.Open());
        Check.Equal("CreateFileW", error.Operation);
        Check.Equal(5, error.NativeErrorCode);
        Check.True(fake.File.IsClosed);
        Check.Equal(0, fake.InitializeCalls);
        Check.Equal(0, fake.FreeCalls);
    }

    private static void InitializeFailure()
    {
        var fake = new FakeDevice { InitializeError = 6 };
        var error = Check.Throws<UsbException>(() => fake.Open());
        Check.Equal("WinUsb_Initialize", error.Operation);
        Check.Equal(6, error.NativeErrorCode);
        Check.True(fake.File.IsClosed);
        Check.Equal(0, fake.FreeCalls);
    }

    private static void InitializeException()
    {
        var fake = new FakeDevice { ThrowOnInitialize = true };
        Check.Throws<InvalidOperationException>(() => fake.Open());
        Check.True(fake.File.IsClosed);
    }

    private static void EmptyInterface()
    {
        var fake = new FakeDevice { InterfaceHandle = 0 };
        Check.Throws<InvalidDataException>(() => fake.Open());
        Check.True(fake.File.IsClosed);
        Check.Equal(0, fake.FreeCalls);
    }

    private static void Ownership()
    {
        var fake = new FakeDevice();
        using var device = fake.Open();
        Check.Equal("test-device", device.DevicePath);
        Check.True(!device.IsDisposed);
        Check.True(!fake.File.IsClosed);
        Check.Equal(0, fake.FreeCalls);
    }

    private static void DisposeOrder()
    {
        var fake = new FakeDevice();
        var device = fake.Open();
        device.Dispose();
        device.Dispose();
        Check.True(device.IsDisposed);
        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
        Check.True(fake.FileWasOpenAtFree);
    }

    private static void ConcurrentDispose()
    {
        var fake = new FakeDevice();
        var device = fake.Open();
        Parallel.For(0, 64, _ => device.Dispose());
        Check.Equal(1, fake.FreeCalls);
        Check.True(fake.File.IsClosed);
    }

    private static void FreeFailure()
    {
        var fake = new FakeDevice { FreeSuccess = false };
        using var device = fake.Open();
        device.Dispose();
        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void FreeException()
    {
        var fake = new FakeDevice { ThrowOnFree = true };
        var device = fake.Open();
        Check.Throws<InvalidOperationException>(() => device.Dispose());
        Check.Throws<InvalidOperationException>(() => device.Dispose());
        Check.True(fake.File.IsClosed);
        Check.Equal(1, fake.FreeCalls);
    }

    private static void Finalizer()
    {
        var fake = new FakeDevice();
        WeakReference reference = ForgetDevice(fake);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Check.True(!reference.IsAlive);
        Check.Equal(1, fake.FreeCalls);
        Check.True(fake.File.IsClosed);
        Check.True(fake.FileWasOpenAtFree);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference ForgetDevice(FakeDevice fake) => new(fake.Open());

    private static void SystemMissingFile()
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "device");
        var error = Check.Throws<UsbException>(() => UsbDevice.Open(missing));
        Check.Equal("CreateFileW", error.Operation);
        Check.True(error.NativeErrorCode != 0);
    }

    private static void SystemInitializeFailure()
    {
        string path = Path.GetTempFileName();
        SafeFileHandle? file = null;
        try
        {
            var error = Check.Throws<UsbException>(() => UsbDevice.OpenCore(path,
                name => file = File.OpenHandle(name, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite, FileOptions.Asynchronous),
                WinUsbNative.WinUsb_Initialize, WinUsbNative.WinUsb_Free));
            Check.Equal("WinUsb_Initialize", error.Operation);
            Check.True(file is { IsClosed: true });
            using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        finally
        {
            file?.Dispose();
            File.Delete(path);
        }
    }

    private sealed class FakeDevice
    {
        internal nint FileHandle = 123, InterfaceHandle = 456;
        internal SafeFileHandle File = null!;
        internal int? InitializeError;
        internal bool ThrowOnInitialize, ThrowOnFree, FreeSuccess = true, FileWasOpenAtFree;
        internal int InitializeCalls, FreeCalls;

        internal UsbDevice Open() => UsbDevice.OpenCore("test-device", CreateFile, Initialize, Free);

        private SafeFileHandle CreateFile(string path)
        {
            Check.Equal("test-device", path);
            File = new SafeFileHandle(FileHandle, ownsHandle: false);
            Marshal.SetLastPInvokeError(5);
            return File;
        }

        private bool Initialize(SafeFileHandle file, out nint handle)
        {
            InitializeCalls++;
            Check.True(ReferenceEquals(File, file) && !file.IsClosed);
            if (ThrowOnInitialize) throw new InvalidOperationException("注入初始化异常。");
            handle = InterfaceHandle; // 即使失败也写入垃圾值，调用方不能将其当作成功资源释放。
            Marshal.SetLastPInvokeError(InitializeError ?? 5);
            return InitializeError is null;
        }

        private bool Free(nint handle)
        {
            Check.Equal(InterfaceHandle, handle);
            Interlocked.Increment(ref FreeCalls);
            FileWasOpenAtFree = !File.IsClosed;
            if (ThrowOnFree) throw new InvalidOperationException("注入释放异常。");
            Marshal.SetLastPInvokeError(6);
            return FreeSuccess;
        }
    }
}
