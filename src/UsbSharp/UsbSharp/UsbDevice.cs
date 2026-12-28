#if WINDOWS
namespace UsbSharp
#else
namespace UsbSharp.WinUsb
#endif
{
    using Microsoft.Win32.SafeHandles;
    using System.Buffers;
    using System.Runtime.InteropServices;
    using UsbSharp.Descriptors;
    using UsbSharp.Interop;
    using UsbSharp.Transfers;

    /// <summary>拥有文件句柄及 WinUSB 接口句柄的设备会话。</summary>
#if WINDOWS
    public sealed partial class UsbDevice : IDisposable, IAsyncDisposable
#else
    internal sealed partial class UsbDevice : IDisposable, IAsyncDisposable
#endif
    {
        // 只替换系统调用边界，供无硬件回归测试使用。
        internal delegate bool InitializeInterface(SafeFileHandle file, out nint interfaceHandle);
        internal delegate bool GetAssociatedNative(nint initialHandle, byte associatedIndex, out nint associatedHandle);
        internal delegate bool QueryInterface(nint handle, byte alternateSettingIndex,
            out UsbInterfaceDescriptor descriptor);
        internal delegate bool QueryPipe(nint handle, byte alternateSettingIndex,
            byte pipeIndex, out WinUsbPipeInformation information);
        internal unsafe delegate bool ReadDescriptorNative(nint handle, byte descriptorType,
            byte index, ushort languageId, byte* buffer, uint length, out uint transferred);
        internal unsafe delegate bool ControlTransferNative(nint handle, WinUsbSetupPacket setup,
            byte* buffer, uint length, uint* transferred, NativeOverlapped* overlapped);
        internal delegate bool GetCurrentSetting(nint handle, out byte settingNumber);
        internal unsafe delegate bool SetPipePolicyNative(nint handle, byte pipeId, uint policy,
            uint valueLength, void* value);
        internal unsafe delegate bool GetPipePolicyNative(nint handle, byte pipeId, uint policy,
            ref uint valueLength, void* value);
        internal unsafe delegate bool PipeTransferNative(nint handle, byte pipeId,
            byte* buffer, uint length, uint* transferred, NativeOverlapped* overlapped);
        internal unsafe delegate bool QueryOverlappedNative(nint handle,
            NativeOverlapped* overlapped, out uint transferred);

        private readonly object _lifecycleSync = new();
        private readonly SafeFileHandle? _file;
        private readonly Func<nint, bool>? _freeInterface;
        private readonly Func<SafeFileHandle, bool>? _cancelIo;
        private nint _interfaceHandle;
        private readonly GetPipePolicyNative _getReadPolicy;
        private readonly OverlappedRequest.QueryNative _queryAsyncResult;
        private readonly OverlappedRequest.CancelNative _cancelAsyncRequest;
        private readonly InterfaceState _initialState;
        private Dictionary<byte, InterfaceState>? _associated;
        private int _disposed;
        private TaskCompletionSource? _closeCompletion;

        // 登记和开始关闭时先持有 _lifecycleSync。请求完成只需这把计数锁。
        private readonly object _requestSync = new();
        // 每个在途同步请求独占事件，完成后会话保留至多四个供后续请求使用。
        private Stack<ManualResetEvent>? _idleSyncEvents;
        private PipeEventPool? _asyncEvents;
        private PipeCompletionPort? _pipePort;
        private int _activeRequests;
        private TaskCompletionSource? _requestsDrained;

        private unsafe UsbDevice(string path, SafeFileHandle file, nint interfaceHandle,
            Func<nint, bool> freeInterface, Func<SafeFileHandle, bool> cancelIo, GetPipePolicyNative getReadPolicy)
        {
            _getReadPolicy = getReadPolicy;
            _initialState = new InterfaceState(interfaceHandle);
            DevicePath = path;
            _freeInterface = freeInterface;
            _file = file;
            _interfaceHandle = interfaceHandle;
            _cancelIo = cancelIo;
            _queryAsyncResult = QueryAsyncResult;
            _cancelAsyncRequest = CancelRequest;
        }

        /// <summary>打开本会话时使用的设备接口路径。</summary>
        public string DevicePath { get; }

        /// <summary>是否已经开始释放本会话。</summary>
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        /// <summary>以 overlapped 模式打开已有接口，并初始化 WinUSB。</summary>
        /// <exception cref="UsbException">打开文件或初始化 WinUSB 失败。</exception>
        public static UsbDevice Open(string devicePath)
        {
            var device = OpenCore(devicePath, CreateDeviceFile,
                WinUsbNative.WinUsb_Initialize, WinUsbNative.WinUsb_Free);
            if (AppContext.TryGetSwitch("UsbSharp.WinUsb.UseThreadPoolIo", out bool enabled) && enabled)
            {
                try { device.EnablePipeCompletionPort(); }
                catch { device.Dispose(); throw; }
            }
            return device;
        }

        internal static unsafe UsbDevice OpenCore(string devicePath,
            Func<string, SafeFileHandle> createFile,
            InitializeInterface initialize,
            Func<nint, bool> freeInterface,
            Func<SafeFileHandle, bool>? cancelIo = null, GetPipePolicyNative? getReadPolicy = null)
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

                var device = new UsbDevice(devicePath, file, interfaceHandle, freeInterface,
                    cancelIo ?? CancelPendingIo, getReadPolicy ?? WinUsbNative.WinUsb_GetPipePolicy);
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

        internal static SafeFileHandle CreateDeviceFile(string devicePath)
        {
            return Kernel32Native.CreateFile(devicePath,
                NativeConstants.GENERIC_READ | NativeConstants.GENERIC_WRITE,
                NativeConstants.FILE_SHARE_READ | NativeConstants.FILE_SHARE_WRITE,
                0, NativeConstants.OPEN_EXISTING, NativeConstants.FILE_FLAG_OVERLAPPED, 0);
        }

        private static unsafe bool CancelPendingIo(SafeFileHandle file)
            => Kernel32Native.CancelIoEx(file, null);

        /// <summary>获取初始接口之后的关联接口，同一会话内重复获取返回同一对象。</summary>
        /// <param name="associatedIndex">关联接口的枚举索引，0 表示第一个关联接口。</param>
        public UsbInterface GetAssociatedInterface(byte associatedIndex)
            => GetAssociatedInterfaceCore(associatedIndex, WinUsbNative.WinUsb_GetAssociatedInterface,
                WinUsbNative.WinUsb_QueryInterfaceSettings);

        internal UsbInterface GetAssociatedInterfaceCore(byte associatedIndex, GetAssociatedNative acquire,
            QueryInterface queryInterface)
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                _associated ??= new();
                if (!_associated.TryGetValue(associatedIndex, out var entry))
                {
                    if (!acquire(_interfaceHandle, associatedIndex, out nint handle))
                        throw new UsbException("WinUsb_GetAssociatedInterface", Marshal.GetLastPInvokeError());
                    if (handle == 0)
                        throw new InvalidDataException("WinUSB 获取关联接口成功，但返回了空句柄。");
                    try
                    {
                        entry = new InterfaceState(handle);
                        _associated.Add(associatedIndex, entry);
                    }
                    catch
                    {
                        FreeInterfaceHandle(handle);
                        throw;
                    }
                }
                if (entry.View is not null)
                    return entry.View;

                // 同一索引重复申请原生句柄可能失败。描述符查询失败后仍可用原句柄重试。
                if (!queryInterface(entry.Handle, 0, out var descriptor))
                    throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());
                var view = new UsbInterface(this, associatedIndex, descriptor.InterfaceNumber);
                entry.View = view;
                return view;
            }
        }

        private InterfaceState GetInterfaceStateLocked(byte? associatedIndex)
            => associatedIndex is byte index ? _associated![index] : _initialState;

        /// <summary>查询初始接口指定 alternate setting 下的非零端点信息。</summary>
        /// <param name="alternateSettingIndex">设置的枚举索引：0 表示第一个设置。</param>
        /// <remarks>返回只读元数据快照；查询不会切换当前设置，也不会包含控制端点零。</remarks>
        public IReadOnlyList<UsbEndpoint> QueryEndpoints(byte alternateSettingIndex = 0)
        {
            return QueryEndpointsCore(alternateSettingIndex,
                WinUsbNative.WinUsb_QueryInterfaceSettings, WinUsbNative.WinUsb_QueryPipe);
        }

        internal IReadOnlyList<UsbEndpoint> QueryEndpointsCore(byte alternateSettingIndex,
            QueryInterface queryInterface, QueryPipe queryPipe, byte? associatedIndex = null)
        {
            // 查询和释放在同一把锁内，保证整个查询期间原生句柄持续有效。
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                InterfaceState state = GetInterfaceStateLocked(associatedIndex);
                state.CheckAvailable();
                nint handle = state.Handle;
                if (!queryInterface(handle, alternateSettingIndex, out var descriptor))
                    throw new UsbException("WinUsb_QueryInterfaceSettings", Marshal.GetLastPInvokeError());

                var endpoints = new UsbEndpoint[descriptor.NumEndpoints];
                for (byte index = 0; index < descriptor.NumEndpoints; index++)
                {
                    if (!queryPipe(handle, alternateSettingIndex, index, out var information))
                        throw new UsbException("WinUsb_QueryPipe", Marshal.GetLastPInvokeError());
                    endpoints[index] = new UsbEndpoint(_lifecycleSync, descriptor.InterfaceNumber,
                        alternateSettingIndex, descriptor.AlternateSetting, information, associatedIndex, state.Generation);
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
                _initialState.CheckAvailable();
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
                _initialState.CheckAvailable();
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

        /// <summary>通过默认控制端点同步传输，返回实际传输字节数。</summary>
        /// <param name="requestType">bmRequestType；bit 7 为 1 时接收，为 0 时发送。</param>
        /// <param name="request">bRequest，含义由标准、类或厂商协议定义。</param>
        /// <param name="value">wValue，含义由请求定义。</param>
        /// <param name="index">wIndex；接口请求的低字节会由 WinUSB 按当前接口设置。</param>
        /// <param name="buffer">IN 的接收区或 OUT 的发送数据，最多 4096 字节；空表示无数据阶段。</param>
        /// <remarks>
        /// wLength 自动取 buffer.Length。接收时只使用返回长度内的数据，发送时也不假定全部完成。
        /// 本方法使用初始接口句柄。标准 SET_INTERFACE 请求会同步等待该接口的设置切换。
        /// 调用阻塞直到原生函数返回；期间其他同步操作和 Dispose 等待同一生命周期锁。
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">buffer 超过 WinUSB 控制传输上限。</exception>
        /// <exception cref="ObjectDisposedException">设备已关闭。</exception>
        /// <exception cref="UsbException">WinUSB 报告传输失败。</exception>
        public unsafe int ControlTransfer(byte requestType, byte request, ushort value,
            ushort index, Span<byte> buffer)
        {
            return ControlTransferCore(requestType, request, value, index,
                buffer, WinUsbNative.WinUsb_ControlTransfer);
        }

        internal unsafe int ControlTransferCore(byte requestType, byte request, ushort value,
            ushort index, Span<byte> buffer, ControlTransferNative transfer,
            SetSettingNative? setSetting = null, AbortPipeNative? abortPipe = null)
        {
            // 标准 SET_INTERFACE 也使用同一切换流程，覆盖直接调用控制传输的既有代码。
            if (requestType == 0x01 && request == 0x0B)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (value > byte.MaxValue || index > byte.MaxValue || !buffer.IsEmpty)
                    throw new ArgumentException("SET_INTERFACE 需要单字节设置值、接口号及空数据阶段。");
                if (s_unpinOwners?.Contains(this) == true)
                    throw new InvalidOperationException("Unpin 回调内不能同步切换所属设备的接口。请在回调返回后切换。");
                SetAlternateSettingCore(null, (byte)value, setSetting ?? WinUsbNative.WinUsb_SetCurrentAlternateSetting,
                    abortPipe ?? WinUsbNative.WinUsb_AbortPipe).GetAwaiter().GetResult();
                return 0;
            }
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                _initialState.CheckAvailable();
                // 控制传输的 WinUSB 上限是 4KB，比 setup.Length 的 USHORT 上限更小。
                if (buffer.Length > 4096)
                    throw new ArgumentOutOfRangeException(nameof(buffer), buffer.Length,
                        "WinUSB 控制传输缓冲区最多为 4096 字节。");

                var setup = new WinUsbSetupPacket
                {
                    RequestType = requestType,
                    Request = request,
                    Value = value,
                    Index = index,
                    Length = (ushort)buffer.Length
                };
                // 只在同步调用期间固定内存；空 Span 的 data 为 null，wLength 为 0。
                fixed (byte* data = buffer)
                {
                    uint count = 0;
                    // OVERLAPPED 传 null 选择同步路径，返回前 count 和 data 始终有效。
                    if (!transfer(_interfaceHandle, setup, data, (uint)buffer.Length, &count, null))
                        throw new UsbException("WinUsb_ControlTransfer", Marshal.GetLastPInvokeError());
                    if (count > (uint)buffer.Length)
                        throw new InvalidDataException("WinUSB 返回的控制传输长度超过缓冲区。");
                    return (int)count;
                }
            }
        }

        /// <summary>从本会话当前设置的 Bulk/Interrupt IN 端点同步读取。</summary>
        /// <param name="endpoint">由本会话的初始接口或关联接口查询到的端点。</param>
        /// <param name="buffer">接收区；空缓冲区通过端点校验后直接返回 0。</param>
        /// <returns>实际接收字节数；只应读取 buffer 的这一部分。</returns>
        /// <remarks>等待期间可在其他管道提交传输。关闭会取消在途读取，并等待其收尾。</remarks>
        public unsafe int Read(UsbEndpoint endpoint, Span<byte> buffer)
        {
            return ReadCore(endpoint, buffer, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
                WinUsbNative.WinUsb_ReadPipe);
        }

        internal unsafe int ReadCore(UsbEndpoint endpoint, Span<byte> buffer,
            GetCurrentSetting getCurrentSetting, PipeTransferNative transfer, QueryOverlappedNative? waitForResult = null)
            => TransferPipeSync(endpoint, buffer, true, getCurrentSetting, transfer, waitForResult ?? WaitForPipeResult);

        /// <summary>向本会话当前设置的 Bulk/Interrupt OUT 端点同步写入。</summary>
        /// <param name="endpoint">由本会话的初始接口或关联接口查询到的端点。</param>
        /// <param name="buffer">待发送数据；空缓冲区仍提交零长度写请求。</param>
        /// <returns>实际发送字节数；不自动重试或补发剩余数据。</returns>
        /// <remarks>不修改发送缓冲区，不自动追加零长度包；策略沿用 WinUSB 当前设置。</remarks>
        public unsafe int Write(UsbEndpoint endpoint, ReadOnlySpan<byte> buffer)
        {
            return WriteCore(endpoint, buffer, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
                WinUsbNative.WinUsb_WritePipe);
        }

        internal unsafe int WriteCore(UsbEndpoint endpoint, ReadOnlySpan<byte> buffer,
            GetCurrentSetting getCurrentSetting, PipeTransferNative transfer, QueryOverlappedNative? waitForResult = null)
            => TransferPipeSync(endpoint, buffer, false, getCurrentSetting, transfer, waitForResult ?? WaitForPipeResult);

        /// <summary>读取指定 Bulk/Interrupt 管道的驱动传输超时，单位为毫秒。</summary>
        /// <returns>当前的 PIPE_TRANSFER_TIMEOUT 值。0 表示该管道禁用驱动传输超时。</returns>
        public unsafe uint GetPipeTimeoutMilliseconds(UsbEndpoint endpoint)
            => GetPipeTimeoutCore(endpoint, WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_GetPipePolicy);

        internal unsafe uint GetPipeTimeoutCore(UsbEndpoint endpoint, GetCurrentSetting getCurrentSetting,
            GetPipePolicyNative getPolicy)
            => ReadUInt32PipePolicy(endpoint, NativeConstants.PIPE_TRANSFER_TIMEOUT, getCurrentSetting, getPolicy);

        /// <summary>查询 WinUSB 为当前 Bulk/Interrupt 管道报告的最大传输长度，单位为字节。</summary>
        /// <param name="endpoint">本会话当前设置中的 IN 或 OUT 端点。</param>
        public unsafe uint GetMaximumTransferSizeBytes(UsbEndpoint endpoint)
            => GetMaximumTransferSizeCore(endpoint, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
                WinUsbNative.WinUsb_GetPipePolicy);

        internal unsafe uint GetMaximumTransferSizeCore(UsbEndpoint endpoint, GetCurrentSetting getCurrentSetting,
            GetPipePolicyNative getPolicy)
            => ReadUInt32PipePolicy(endpoint, NativeConstants.MAXIMUM_TRANSFER_SIZE, getCurrentSetting, getPolicy);

        private unsafe uint ReadUInt32PipePolicy(UsbEndpoint endpoint, uint policy, GetCurrentSetting getCurrentSetting,
            GetPipePolicyNative getPolicy)
        {
            lock (_lifecycleSync)
            {
                nint handle = ValidatePipeEndpointLocked(endpoint, isRead: null, getCurrentSetting).Handle;
                return ReadPolicyValue<uint>(handle, endpoint.PipeId, policy, getPolicy);
            }
        }

        /// <summary>设置指定 Bulk/Interrupt 管道的驱动传输超时，单位为毫秒。</summary>
        /// <param name="endpoint">本会话当前设置中的 IN 或 OUT 端点。</param>
        /// <param name="milliseconds">0 表示禁用驱动传输超时。</param>
        /// <remarks>建议在提交该管道的读写前设置。请求在 WinUSB 队列中的等待时间不计入超时。</remarks>
        public unsafe void SetPipeTimeoutMilliseconds(UsbEndpoint endpoint, uint milliseconds)
            => SetPipeTimeoutCore(endpoint, milliseconds, WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_SetPipePolicy);

        internal unsafe void SetPipeTimeoutCore(UsbEndpoint endpoint, uint milliseconds,
            GetCurrentSetting getCurrentSetting, SetPipePolicyNative setPolicy)
        {
            lock (_lifecycleSync)
            {
                nint handle = ValidatePipeEndpointLocked(endpoint, isRead: null, getCurrentSetting).Handle;
                GetInterfaceStateLocked(endpoint.AssociatedInterfaceIndex).CheckReader(endpoint.PipeId);
                if (!setPolicy(handle, endpoint.PipeId, NativeConstants.PIPE_TRANSFER_TIMEOUT,
                    sizeof(uint), &milliseconds))
                    throw new UsbException("WinUsb_SetPipePolicy", Marshal.GetLastPInvokeError(), endpoint.PipeId);
            }
        }

        // 管道策略对两个方向都适用，此时 isRead 为 null。
        private InterfaceState ValidatePipeEndpointLocked(UsbEndpoint endpoint, bool? isRead,
            GetCurrentSetting getCurrentSetting, bool allowRecovery = false, bool ordinaryAsync = false)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);
            ArgumentNullException.ThrowIfNull(endpoint);
            // 复用锁对象作为身份标识，不让快照反向持有设备对象。
            if (!ReferenceEquals(endpoint.SessionToken, _lifecycleSync))
                throw new ArgumentException("端点必须来自当前打开会话。", nameof(endpoint));
            if (endpoint.TransferType is not (UsbTransferType.Bulk or UsbTransferType.Interrupt))
                throw new NotSupportedException("此管道操作仅支持 Bulk 和 Interrupt 端点。");
            if (endpoint.Number == 0 || (endpoint.PipeId & 0x70) != 0)
                throw new ArgumentException("非零管道的端点地址无效。", nameof(endpoint));
            if (isRead is bool read && endpoint.IsIn != read)
                throw new ArgumentException(read ? "读取需要 IN 端点。" : "写入需要 OUT 端点。", nameof(endpoint));

            InterfaceState state = GetInterfaceStateLocked(endpoint.AssociatedInterfaceIndex);
            state.CheckEndpoint(endpoint, allowRecovery);
            bool single = ordinaryAsync && _singleAlternates?[endpoint.InterfaceNumber] == endpoint.AlternateSetting;
            if (single && state.ConfirmedGeneration == state.Generation) return state;
            if (ordinaryAsync && _countAlternateQueries) _alternateQueries++;
            if (!getCurrentSetting(state.Handle, out byte currentSetting))
                throw new UsbException("WinUsb_GetCurrentAlternateSetting", Marshal.GetLastPInvokeError(), endpoint.PipeId);
            // QueryEndpoints 使用枚举索引；这里比较描述符里的设置值，而不是枚举索引。
            if (endpoint.AlternateSetting != currentSetting)
                throw new InvalidOperationException($"端点属于设置 {endpoint.AlternateSetting}，当前激活的是 {currentSetting}。");
            if (single) state.ConfirmedGeneration = state.Generation;
            return state;
        }

        private static unsafe bool WaitForPipeResult(nint handle, NativeOverlapped* overlapped, out uint count)
            => WinUsbNative.WinUsb_GetOverlappedResult(handle, overlapped, out count, wait: true);

        // 同步基准的工作线程停止后，AbortPipeAsync 会在同一生命周期锁内检查在途请求。
        internal unsafe int TransferWhileRunning(UsbEndpoint endpoint, Span<byte> buffer, CancellationToken stopBeforeSubmit)
            => TransferPipeSync(endpoint, buffer, endpoint.IsIn, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
                endpoint.IsIn ? WinUsbNative.WinUsb_ReadPipe : WinUsbNative.WinUsb_WritePipe, WaitForPipeResult, stopBeforeSubmit);

        internal unsafe int TransferPipeSync(UsbEndpoint endpoint, ReadOnlySpan<byte> buffer, bool isRead,
            GetCurrentSetting getCurrentSetting, PipeTransferNative transfer, QueryOverlappedNative waitForResult,
            CancellationToken stopBeforeSubmit = default)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            string operation = isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe";
            InterfaceState? admitted = null;
            ManualResetEvent? completed = null;
            NativeOverlapped overlapped = default;
            byte empty = 0;
            try
            {
                // 同步调用一直保有调用栈和 fixed 区域，直到驱动返回终态。
                fixed (byte* data = buffer)
                {
                    lock (_lifecycleSync)
                    {
                        stopBeforeSubmit.ThrowIfCancellationRequested();
                        var state = ValidatePipeEndpointLocked(endpoint, isRead, getCurrentSetting);
                        state.CheckReader(endpoint.PipeId);
                        if (isRead && buffer.IsEmpty) return 0;
                        if (isRead) ValidateRawReadLocked(state, endpoint, buffer.Length);
                        lock (_requestSync)
                        {
                            _idleSyncEvents ??= new Stack<ManualResetEvent>(4);
                            if (_idleSyncEvents.TryPop(out completed)) completed.Reset();
                            else completed = new ManualResetEvent(false);
                        }
                        overlapped.EventHandle = completed.SafeWaitHandle.DangerousGetHandle() | 1;
                        RegisterPipeRequest(state, endpoint.PipeId);
                        admitted = state;
                        if (!transfer(state.Handle, endpoint.PipeId, buffer.IsEmpty ? &empty : data,
                            (uint)buffer.Length, null, &overlapped))
                        {
                            int error = Marshal.GetLastPInvokeError();
                            if (error != NativeConstants.ERROR_IO_PENDING)
                                throw new UsbException(operation, error, endpoint.PipeId);
                        }
                    }

                    // 关联接口也用初始句柄查完成结果。关闭和管道维护都要等本请求退出。
                    uint count;
                    while (!waitForResult(_interfaceHandle, &overlapped, out count))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error is not (NativeConstants.ERROR_IO_INCOMPLETE or NativeConstants.ERROR_IO_PENDING))
                            throw new UsbException(operation, error, endpoint.PipeId);
                    }
                    if (count > (uint)buffer.Length)
                        throw new InvalidDataException("WinUSB 返回的管道传输长度超过缓冲区。");
                    return (int)count;
                }
            }
            finally
            {
                if (completed is not null)
                {
                    lock (_requestSync)
                    {
                        if (admitted is not null && _idleSyncEvents!.Count < 4) _idleSyncEvents.Push(completed);
                        else completed.Dispose();
                    }
                }
                if (admitted is not null) ReleasePipeRequest(admitted, endpoint.PipeId);
            }
        }

        /// <summary>从本会话当前设置的 Bulk/Interrupt IN 端点异步读取。</summary>
        /// <param name="endpoint">由本会话的初始接口或关联接口查询到的端点。</param>
        /// <param name="buffer">接收区。空缓冲区通过端点校验后返回 0。</param>
        /// <returns>完成时的实际接收字节数，可能小于缓冲区长度。</returns>
        /// <remarks>在返回的 Task 结束前保留缓冲区的所有权，并保持该区域专用于本次传输。</remarks>
        public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer)
            => ReadAsync(endpoint, buffer, CancellationToken.None);

        /// <summary>异步读取 IN 端点，允许使用令牌取消本次传输。</summary>
        /// <remarks>已取消的令牌会直接返回已取消的任务。在途请求按原生最终结果完成，
        /// 请等待原始任务结束后再复用缓冲区。</remarks>
        public unsafe Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer, CancellationToken cancellationToken)
        {
            return TransferAsyncCore(endpoint, buffer, isRead: true,
                WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_ReadPipe,
                cancellationToken: cancellationToken);
        }

        /// <summary>向本会话当前设置的 Bulk/Interrupt OUT 端点异步写入。</summary>
        /// <param name="endpoint">由本会话的初始接口或关联接口查询到的端点。</param>
        /// <param name="buffer">发送区。空缓冲区仍提交零长度写请求。</param>
        /// <returns>完成时的实际发送字节数，可能小于待发送长度。</returns>
        /// <remarks>在返回的 Task 结束前保留缓冲区的所有权和内容。调用方按协议处理短写。</remarks>
        public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer)
            => WriteAsync(endpoint, buffer, CancellationToken.None);

        /// <summary>异步写入 OUT 端点，允许使用令牌取消本次传输。</summary>
        /// <remarks>已取消的令牌会直接返回已取消的任务。在途请求按原生最终结果完成，
        /// 请等待原始任务结束后再复用缓冲区。</remarks>
        public unsafe Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        {
            return TransferAsyncCore(endpoint, buffer, isRead: false,
                WinUsbNative.WinUsb_GetCurrentAlternateSetting, WinUsbNative.WinUsb_WritePipe,
                cancellationToken: cancellationToken);
        }

        private unsafe bool CancelRequest(NativeOverlapped* overlapped)
            => Kernel32Native.CancelIoEx(_file!, overlapped);

        private unsafe bool QueryAsyncResult(NativeOverlapped* overlapped, out uint count)
        {
            count = 0;
            return WinUsbNative.WinUsb_GetOverlappedResult(_interfaceHandle, overlapped, out count, wait: false);
        }

        internal bool UsesThreadPoolIo => _pipePort is not null;

        internal void EnablePipeCompletionPort(Action<IThreadPoolWorkItem>? dispatchCancellation = null)
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (_asyncEvents is not null || _pipePort is not null) throw new InvalidOperationException("Select the completion backend before the first pipe transfer.");
                _pipePort = new PipeCompletionPort(_file!, dispatchCancellation);
            }
        }

        internal void EnableDeviceCompletionWaitExperiment()
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (_asyncEvents is not null || _pipePort is not null) throw new InvalidOperationException("请在第一次异步管道传输前选择等待方式。");
                _asyncEvents = new PipeEventPool(new DeviceCompletionWait());
            }
        }

        internal unsafe Task<int> TransferAsyncCore(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer,
            bool isRead, GetCurrentSetting getCurrentSetting, PipeTransferNative transfer,
            QueryOverlappedNative? query = null, OverlappedRequest.RegisterWait? registerWait = null,
            CancellationToken cancellationToken = default, OverlappedRequest.CancelNative? cancel = null)
        {
            if (cancellationToken.IsCancellationRequested)
                return Task.FromCanceled<int>(cancellationToken);
            if (cancellationToken.CanBeCanceled)
                cancel ??= _cancelAsyncRequest;
            InterfaceState state;
            PipeRecovery? lastRecovery;
            PipeEventPool? pool;
            PipeCompletionPort? port;
            lock (_lifecycleSync)
            {
                state = ValidatePipeEndpointLocked(endpoint, isRead, getCurrentSetting, ordinaryAsync: true);
                state.CheckReader(endpoint.PipeId);
                if (isRead && buffer.IsEmpty)
                    return Task.FromResult(0);
                if (isRead) ValidateRawReadLocked(state, endpoint, buffer.Length);
                port = registerWait is null ? _pipePort : null;
                // Array Pin cannot re-enter the device. Keep validation and submission in this
                // critical section. A MemoryManager may run user code, even if it exposes an array.
                if (port is not null && !MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(buffer, out _))
                {
                    try
                    {
                        var idle = state.IdlePortRequests ??= new PortArrayRequest?[32];
                        int index = endpoint.Number + (isRead ? 16 : 0);
                        var request = Interlocked.Exchange(ref idle[index], null) ?? new PortArrayRequest(
                            this, state, endpoint.PipeId, isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe", port, idle, index);
                        request.Prepare(buffer);
                        return request.StartWithNotifications((request, transfer, cancellationToken), PortArrayRequest.Submit,
                            query is null ? _queryAsyncResult : BindQuery(query), null, cancellationToken, cancel);
                    }
                    catch (Exception ex) { return OverlappedRequest.FailedTask(ex); }
                }
                lastRecovery = state.Recoveries.GetValueOrDefault(endpoint.PipeId);
                pool = port is null && registerWait is null ? (_asyncEvents ??= new PipeEventPool()) : null;
            }

            // Pin 可重入设备，因此提交时再核对端点、策略和关闭状态。
            try
            {
                var request = new PipeSubmission(this, state, endpoint, lastRecovery, transfer, cancellationToken,
                    buffer, isRead ? "WinUsb_ReadPipe" : "WinUsb_WritePipe", pool, port);
                return request.StartWithNotifications(request, PipeSubmission.Submit,
                    query is null ? _queryAsyncResult : BindQuery(query), registerWait, cancellationToken, cancel);
            }
            catch (Exception ex) { return OverlappedRequest.FailedTask(ex); }
        }

        // Only request identity and drain accounting survive the native submit call.
        // Submit runs synchronously under the lifecycle lock acquired by TransferAsyncCore.
        private sealed class PortArrayRequest(UsbDevice owner, InterfaceState state, byte pipeId,
            string operation, PipeCompletionPort port, PortArrayRequest?[] idle, int index)
            : OverlappedRequest(operation, pipeId, port)
        {
            private bool _admitted;

            internal void Prepare(ReadOnlyMemory<byte> buffer) => PreparePortArray(buffer);

            protected override void ReturnPortArray() => Interlocked.CompareExchange(ref idle[index], this, null);

            internal static unsafe bool Submit((PortArrayRequest Request, PipeTransferNative Transfer, CancellationToken Token) args,
                byte* data, uint length, NativeOverlapped* overlapped)
            {
                args.Token.ThrowIfCancellationRequested();
                return args.Request.SubmitLocked(args.Transfer, data, length, overlapped);
            }

            private unsafe bool SubmitLocked(PipeTransferNative transfer, byte* data, uint length, NativeOverlapped* overlapped)
            {
                owner.RegisterPipeRequest(state, PortPipeId);
                _admitted = true;
                return transfer(state.Handle, PortPipeId, data, length, null, overlapped);
            }

            protected override bool IsChangingInterface => Volatile.Read(ref state.Changing);

            protected override void OnReleased()
            {
                if (_admitted) owner.ReleasePipeRequest(state, PortPipeId);
                _admitted = false;
            }
        }

        // 测试可以按请求替换查询入口，正式读写共用会话创建时绑定的初始接口查询。
        private unsafe OverlappedRequest.QueryNative BindQuery(QueryOverlappedNative query)
            => (NativeOverlapped* overlapped, out uint count) => query(_interfaceHandle, overlapped, out count);

        private sealed class PipeSubmission(UsbDevice device, InterfaceState state, UsbEndpoint endpoint,
            PipeRecovery? lastRecovery, PipeTransferNative transfer, CancellationToken token,
            ReadOnlyMemory<byte> buffer, string operation, PipeEventPool? pool, PipeCompletionPort? port)
            : OverlappedRequest(buffer, operation, endpoint.PipeId, device, pool, port)
        {
            private readonly UsbDevice _device = device;
            private bool _admitted;

            protected override bool IsChangingInterface => Volatile.Read(ref state.Changing);

            protected override void OnReleased()
            {
                if (_admitted) _device.ReleasePipeRequest(state, endpoint.PipeId);
            }

            internal static unsafe bool Submit(PipeSubmission request, byte* data, uint length, NativeOverlapped* overlapped)
                => request.Submit(data, length, overlapped);

            private unsafe bool Submit(byte* data, uint length, NativeOverlapped* overlapped)
            {
                byte pipeId = endpoint.PipeId;
                bool submitted;
                int error;
                lock (_device._lifecycleSync)
                {
                    ObjectDisposedException.ThrowIf(_device.IsDisposed, _device);
                    state.CheckEndpoint(endpoint);
                    state.CheckReader(pipeId);
                    if (state.Recoveries.GetValueOrDefault(pipeId) != lastRecovery)
                        throw new InvalidOperationException("准备传输期间管道已执行维护，请重新提交。");
                    if (endpoint.IsIn) _device.ValidateRawReadLocked(state, endpoint, (int)length);
                    token.ThrowIfCancellationRequested();
                    _device.RegisterPipeRequest(state, pipeId);
                    _admitted = true;
                    submitted = transfer(state.Handle, pipeId, data, length, null, overlapped);
                    error = submitted ? 0 : Marshal.GetLastPInvokeError();
                }
                if (!submitted) Marshal.SetLastPInvokeError(error);
                return submitted;
            }
        }

        // 调用方持有 _lifecycleSync，登记和原生投递完成后才允许开始取消。
        private void RegisterPipeRequest(InterfaceState state, byte pipeId)
        {
            lock (_requestSync)
            {
                state.ActivePipes[pipeId] = state.ActivePipes.GetValueOrDefault(pipeId) + 1;
                _activeRequests++;
            }
        }

        private void ReleasePipeRequest(InterfaceState state, byte pipeId)
        {
            lock (_requestSync)
            {
                if (--state.ActivePipes[pipeId] == 0)
                {
                    state.ActivePipes.Remove(pipeId);
                    if (state.Recoveries.TryGetValue(pipeId, out var recovery))
                        recovery.Drained?.TrySetResult();
                }
                if (state.ActivePipes.Count == 0 && state.ActiveControls == 0)
                    state.Drained?.TrySetResult();
                _activeRequests--;
                SignalDeviceDrainedLocked();
            }
        }

        [ThreadStatic] private static Stack<UsbDevice>? s_unpinOwners;

        internal void UnpinCustomBuffer(MemoryHandle pin)
        {
            var owners = s_unpinOwners ??= new();
            owners.Push(this);
            try { pin.Dispose(); }
            finally { owners.Pop(); }
        }

        /// <summary>停止接纳，取消并等待在途管道请求，最后释放接口和文件。</summary>
        /// <remarks>会阻塞调用线程；重复或并发关闭等待同一次收尾并观察同一关闭错误。</remarks>
        public void Dispose()
        {
            if (s_unpinOwners?.Contains(this) == true)
                throw new InvalidOperationException("Unpin 回调内不能同步关闭所属设备。可以发起 DisposeAsync，在回调返回后等待。");
            try
            {
                BeginClose().GetAwaiter().GetResult();
            }
            finally
            {
                GC.SuppressFinalize(this);
            }
        }

        /// <summary>停止接纳并异步等待在途请求收尾，然后释放接口和文件。</summary>
        /// <remarks>
        /// IsDisposed 表示已停止接纳；返回的 ValueTask 完成才表示句柄已释放。
        /// 取消失败也继续等待原生终态；驱动一直不完成时，关闭也不会提前返回。
        /// 获取生命周期锁仍可能等待同步控制传输等操作返回。
        /// </remarks>
        public async ValueTask DisposeAsync()
        {
            try { await BeginClose().ConfigureAwait(false); }
            finally { GC.SuppressFinalize(this); }
        }

        private Task BeginClose()
        {
            Task drained;
            Task[]? readerDrains;
            bool cancelTransfers;
            TaskCompletionSource completion;
            Exception? failure = null;
            lock (_lifecycleSync)
            {
                if (_closeCompletion is not null)
                    return _closeCompletion.Task;
                completion = _closeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _disposed, 1);
                readerDrains = CloseReadersLocked();
                lock (_requestSync)
                {
                    // 新请求已无法进入。检查计数与安装信号必须一起完成，以免错过最后一次退场。
                    cancelTransfers = _activeRequests != 0;
                    drained = !cancelTransfers && _activeMaintenance == 0 ? Task.CompletedTask
                        : (_requestsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }

                if (cancelTransfers)
                {
                    try
                    {
                        // 只取消本会话独占拥有的文件，不保存可能被并发释放的请求指针。
                        if (!_cancelIo!(_file!))
                        {
                            int error = Marshal.GetLastPInvokeError();
                            if (error != NativeConstants.ERROR_NOT_FOUND)
                                failure = new UsbException("CancelIoEx", error);
                        }
                    }
                    catch (Exception exception) { failure = exception; }
                }
            }
            // 发起取消的调用已返回，排空完成后才允许释放设备句柄。
            _ = FinishCloseAsync(drained, readerDrains, completion, failure);
            return completion.Task;
        }

        private async Task FinishCloseAsync(Task drained, Task[]? readerDrains, TaskCompletionSource completion, Exception? failure)
        {
            try
            {
                await drained.ConfigureAwait(false);
                if (readerDrains is not null)
                {
                    try { await Task.WhenAll(readerDrains).ConfigureAwait(false); }
                    catch (Exception ex) { failure ??= ex; }
                }
                nint interfaceHandle = Interlocked.Exchange(ref _interfaceHandle, 0);
                try
                {
                    if (_associated is not null)
                    {
                        foreach (var entry in _associated.Values)
                        {
                            try { FreeInterfaceHandle(entry.Handle); }
                            catch (Exception exception) { failure ??= exception; }
                        }
                        _associated.Clear();
                    }
                    if (interfaceHandle != 0)
                        FreeInterfaceHandle(interfaceHandle);
                }
                finally
                {
                    _pipePort?.Dispose();
                    _asyncEvents?.Dispose();
                    if (_idleSyncEvents is { } idle)
                        while (idle.TryPop(out var pipeEvent)) pipeEvent.Dispose();
                    _file?.Dispose();
                }
            }
            catch (Exception exception) { failure ??= exception; }
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }

        private void FreeInterfaceHandle(nint handle)
        {
            if (!_freeInterface!(handle))
                System.Diagnostics.Trace.TraceWarning($"WinUsb_Free 失败，Win32={Marshal.GetLastPInvokeError()}。");
        }

        /// <summary>回收未显式释放的设备资源。</summary>
        ~UsbDevice()
        {
            try
            {
                BeginClose().GetAwaiter().GetResult();
            }
            catch
            {
                // 终结器作为忘记 Dispose 的回收兜底，不能向终结器线程抛异常。
            }
        }

    }
}
