namespace UsbSharp
{
    using Microsoft.Win32.SafeHandles;
    using System.Buffers;
    using System.Runtime.InteropServices;
    using UsbSharp.Descriptors;
    using UsbSharp.Interop;

    /// <summary>拥有文件句柄和初始 WinUSB 接口句柄的设备会话。</summary>
    public sealed class UsbDevice : IDisposable
    {
        // 只替换打开阶段的系统边界，供失败路径测试使用。
        internal delegate bool InitializeInterface(SafeFileHandle file, out nint interfaceHandle);
        internal delegate bool QueryInterface(nint handle, byte alternateSettingIndex,
            out UsbInterfaceDescriptor descriptor);
        internal delegate bool QueryPipe(nint handle, byte alternateSettingIndex,
            byte pipeIndex, out WinUsbPipeInformation information);
        internal unsafe delegate bool ReadDescriptorNative(nint handle, byte descriptorType,
            byte index, ushort languageId, byte* buffer, uint length, out uint transferred);

        private readonly object _lifecycleSync = new();
        private readonly SafeFileHandle? _file;
        private readonly Func<nint, bool>? _freeInterface;
        private nint _interfaceHandle;
        private int _disposed;

        private UsbDevice(string path, SafeFileHandle file, nint interfaceHandle,
            Func<nint, bool> freeInterface)
        {
            DevicePath = path;
            _freeInterface = freeInterface;
            _file = file;
            _interfaceHandle = interfaceHandle;
        }

        /// <summary>打开本会话时使用的设备接口路径。</summary>
        public string DevicePath { get; }

        /// <summary>是否已经开始释放本会话。</summary>
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>以 overlapped 模式打开已有接口，并初始化 WinUSB。</summary>
        /// <exception cref="UsbException">打开文件或初始化 WinUSB 失败。</exception>
        public static UsbDevice Open(string devicePath)
        {
            return OpenCore(devicePath, CreateDeviceFile,
                WinUsbNative.WinUsb_Initialize, WinUsbNative.WinUsb_Free);
        }

        internal static UsbDevice OpenCore(string devicePath,
            Func<string, SafeFileHandle> createFile,
            InitializeInterface initialize,
            Func<nint, bool> freeInterface)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(devicePath);

            SafeFileHandle? file = null;
            nint interfaceHandle = 0;
            try
            {
                file = createFile(devicePath);
                if (file.IsInvalid)
                    throw new UsbException("CreateFileW", Marshal.GetLastPInvokeError());

                if (!initialize(file, out nint initializedHandle))
                    throw new UsbException("WinUsb_Initialize", Marshal.GetLastPInvokeError());

                interfaceHandle = initializedHandle;
                if (interfaceHandle == 0)
                    throw new InvalidDataException("WinUSB 初始化成功，但未返回有效接口句柄。");

                var device = new UsbDevice(devicePath, file, interfaceHandle, freeInterface);
                // 到此才把资源所有权从本方法转交给设备对象。
                file = null;
                interfaceHandle = 0;
                return device;
            }
            finally
            {
                // 任何中途失败都回滚；始终先释放接口，再关闭原始文件。
                try
                {
                    if (interfaceHandle != 0)
                        freeInterface(interfaceHandle);
                }
                finally
                {
                    file?.Dispose();
                }
            }
        }

        private static SafeFileHandle CreateDeviceFile(string devicePath)
        {
            return Kernel32Native.CreateFile(devicePath,
                NativeConstants.GENERIC_READ | NativeConstants.GENERIC_WRITE,
                NativeConstants.FILE_SHARE_READ | NativeConstants.FILE_SHARE_WRITE,
                0, NativeConstants.OPEN_EXISTING, NativeConstants.FILE_FLAG_OVERLAPPED, 0);
        }

        /// <summary>查询初始接口指定 alternate setting 下的非零端点信息。</summary>
        /// <param name="alternateSettingIndex">设置的枚举索引：0 表示第一个设置。</param>
        /// <remarks>返回只读元数据快照；查询不会切换当前设置，也不会包含控制端点零。</remarks>
        public IReadOnlyList<UsbEndpoint> QueryEndpoints(byte alternateSettingIndex = 0)
        {
            return QueryEndpointsCore(alternateSettingIndex,
                WinUsbNative.WinUsb_QueryInterfaceSettings, WinUsbNative.WinUsb_QueryPipe);
        }

        internal IReadOnlyList<UsbEndpoint> QueryEndpointsCore(byte alternateSettingIndex,
            QueryInterface queryInterface, QueryPipe queryPipe)
        {
            // 查询和释放在同一把锁内，保证整个查询期间原生句柄持续有效。
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (!queryInterface(_interfaceHandle, alternateSettingIndex, out var descriptor))
                    throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());

                var endpoints = new UsbEndpoint[descriptor.NumEndpoints];
                for (byte index = 0; index < descriptor.NumEndpoints; index++)
                {
                    if (!queryPipe(_interfaceHandle, alternateSettingIndex, index, out var information))
                        throw new UsbException("WinUsb_QueryPipe", Marshal.GetLastPInvokeError());
                    endpoints[index] = new UsbEndpoint(descriptor.InterfaceNumber,
                        alternateSettingIndex, descriptor.AlternateSetting, information);
                }

                return Array.AsReadOnly(endpoints);
            }
        }

        /// <summary>同步读取原始描述符，返回实际复制到 buffer 的字节数。</summary>
        /// <param name="descriptorType">USB bDescriptorType 值。</param>
        /// <param name="descriptorIndex">描述符索引。</param>
        /// <param name="languageId">字符串描述符的语言 ID；其他类型通常传 0。</param>
        /// <param name="buffer">调用方提供的非空缓冲区。</param>
        /// <remarks>不解析描述符；成功返回 0 也可能表示缓冲区不足，不能用此 API 探测长度。</remarks>
        public unsafe int ReadDescriptor(byte descriptorType, byte descriptorIndex,
            ushort languageId, Span<byte> buffer)
        {
            return ReadDescriptorCore(descriptorType, descriptorIndex, languageId,
                buffer, WinUsbNative.WinUsb_GetDescriptor);
        }

        internal int ReadDescriptorCore(byte descriptorType, byte descriptorIndex,
            ushort languageId, Span<byte> buffer, ReadDescriptorNative readDescriptor)
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                return ReadDescriptorLocked(descriptorType, descriptorIndex, languageId, buffer, readDescriptor);
            }
        }

        /// <summary>读取整个配置描述符集合，并校验配置头、总长和描述符链边界。</summary>
        /// <remarks>返回独立字节数组；descriptorIndex 是配置索引，不是 bConfigurationValue。</remarks>
        public unsafe byte[] ReadConfigurationDescriptor(byte descriptorIndex = 0)
        {
            return ReadConfigurationDescriptorCore(descriptorIndex, WinUsbNative.WinUsb_GetDescriptor);
        }

        internal byte[] ReadConfigurationDescriptorCore(byte descriptorIndex, ReadDescriptorNative readDescriptor)
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                // wTotalLength 为 USHORT。WinUSB 不保证在缓冲区不足时返回可探测的头部。
                const int maximumLength = ushort.MaxValue;
                byte[] rented = ArrayPool<byte>.Shared.Rent(maximumLength);
                try
                {
                    int count = ReadDescriptorLocked(UsbDescriptorParser.ConfigurationType,
                        descriptorIndex, 0, rented.AsSpan(0, maximumLength), readDescriptor);
                    ReadOnlySpan<byte> descriptor = rented.AsSpan(0, count);
                    UsbDescriptorParser.ValidateConfiguration(descriptor);
                    return descriptor.ToArray();
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private unsafe int ReadDescriptorLocked(byte descriptorType, byte descriptorIndex,
            ushort languageId, Span<byte> buffer, ReadDescriptorNative readDescriptor)
        {
            if (buffer.IsEmpty)
                throw new ArgumentException("描述符接收缓冲区不能为空。", nameof(buffer));

            fixed (byte* data = buffer)
            {
                if (!readDescriptor(_interfaceHandle, descriptorType, descriptorIndex,
                    languageId, data, (uint)buffer.Length, out uint count))
                    throw new UsbException("WinUsb_GetDescriptor", Marshal.GetLastPInvokeError());
                if (count > (uint)buffer.Length)
                    throw new InvalidDataException("WinUSB 返回的描述符长度超过接收缓冲区。");
                return (int)count;
            }
        }

        public void Dispose()
        {
            try
            {
                DisposeCore();
            }
            finally
            {
                GC.SuppressFinalize(this);
            }
        }

        private void DisposeCore()
        {
            lock (_lifecycleSync)
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                    return;

                nint interfaceHandle = Interlocked.Exchange(ref _interfaceHandle, 0);
                try
                {
                    if (interfaceHandle != 0 && !_freeInterface!(interfaceHandle))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        System.Diagnostics.Trace.TraceWarning($"WinUsb_Free 失败，Win32={error}。");
                    }
                }
                finally
                {
                    _file?.Dispose();
                }
            }
        }

        ~UsbDevice()
        {
            try
            {
                DisposeCore();
            }
            catch
            {
                // 终结器作为忘记 Dispose 的回收兜底，不能向终结器线程抛异常。
            }
        }

    }
}
