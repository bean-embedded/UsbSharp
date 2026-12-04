# 原生 libusb 与 UsbSharp 的公开 API 能力对照

2026-12-04。对照基线为原生 C 库 **libusb v1.0.30** 的 `libusb.h` 和 UsbSharp `5f2fddc`。基线下方保留原需求。新增 API 已在 `0.1.0-preview.4` 实现。[libusb 官方头文件](https://github.com/libusb/libusb/blob/v1.0.30/libusb/libusb.h) · [UsbSharp 包使用说明](公开API.md) · [阶段 10 正式规范](阶段10-API规范.md)

## 预览包使用入口

| 应用需求 | `0.1.0-preview.4` 入口 | 使用说明 |
| --- | --- | --- |
| 读取设备身份、字符串 | `ReadDeviceDescriptor()`、`ReadSupportedLanguageIds()`、`ReadStringDescriptor(index, languageId)` | 检查字符串索引后再读。型号相同的设备可按序列号或 `UsbDeviceInfo.ReadLocationPaths()` 选择。 |
| 异步 EP0 | `device.ControlReadAsync(...)` / `ControlWriteAsync(...)`，关联接口上也有同名方法 | 设备级请求使用初始接口。接口接收方传接口号，端点接收方传当前设置的端点地址，均放在 `index` 低字节。`SET_INTERFACE` 进入原有设置切换流程，令牌可在设置提交前取消。请求缓冲区最多 4096 字节，原任务结束后可复用。 |
| 按配置索引、配置值或当前配置遍历 | `ReadConfiguration(index)`、`ReadConfigurationByValue(value)`、`ReadActiveConfiguration()` | `UsbSharp.Descriptors.UsbConfigurationDescriptor.Parse(bytes)` 可离线解析。先选接口组和备用设置，再按地址选端点。`Raw` 保留原始字节。 |
| 查询速度和 USB 3.x 能力 | `GetConnectionSpeed()`、`ReadBosDescriptor()`、`UsbEndpointDescriptor.Companion` | WinUSB 的高速结果表示高速或更高。BOS 列出 USB 2.0 Extension、SuperSpeed 与 Container ID，未知类型保留原始描述符。 |
| 型号热插拔 | `UsbDeviceWatcher.WatchAsync(ushort vendorId, ushort productId, CancellationToken)` | 初始快照按型号筛选，到达时查询接口属性，移除时沿用缓存的连接代数。 |
| 传输失败后的字节数 | `ReadWithProgressAsync` / `WriteWithProgressAsync` 返回 `UsbTransferResult` | 成功返回实际字节数。读取超时仅在原生终态报告正数且不超过缓冲区时保留该数。其他原生失败返回 `Error` 与可空的 `BytesTransferred`。取消仍保留原令牌。写失败时设备已接受的数量未知。 |

**验证记录。** Windows x64 的 USB2CANFD-S 实测了 Unicode 厂商、型号、序列号、四条位置路径，以及包含三个接口组的活动配置 1。设备 GET_STATUS 返回 2 字节，关联接口 GET_INTERFACE 返回 1 字节，关联端点 GET_STATUS 返回 2 字节。型号监听收到初始 Present，读取会话独占时拒绝 SET_INTERFACE。板卡的 bcdUSB 为 0x0200，BOS 请求返回 Win32 31。SuperSpeed/BOS 字段及未知能力使用离线报文验证。

**超时记录。** 在关联接口的 0x82 IN 上启用 IgnoreShortPackets、250 ms 超时并接收 1024 字节。交替测试空闲读取与一笔 GET_VERSION，六轮都收到 Win32 121。空闲时原生计数为 0，公开结果为 `null`。已经收到应答时，驱动报告的 42 字节与应答长度和 CRC 相符，公开结果为 42。脚本结束时恢复原管道策略。此值是驱动报告的进度，重发仍需遵守设备协议。

```powershell
dotnet run --project tests/UsbSharp.Tests -c Release -- --usb2canfd-timeout-progress
```

## 原始对照与设计依据（5f2fddc）

| 优先级 | 原生 libusb 入口 | UsbSharp 现状 | 建议的公开能力 |
| --- | --- | --- | --- |
| 第一批：读取产品名、厂商和序列号 | `libusb_get_device_descriptor`、`libusb_get_string_descriptor`、`libusb_get_string_descriptor_ascii`、`libusb_get_device_string` | `ReadDescriptor` 接受描述符类型、索引与 LANGID，应用要自行解析字节。VID/PID 枚举可返回同型号的多个接口路径。 | 在打开的 `UsbDevice` 上提供类型化设备描述符、语言 ID 列表和 Unicode 字符串读取。调用方能先判断设备是否声明序列号，再按设备支持的语言读取。 |
| 第二批：异步控制传输 | `libusb_control_transfer`，以及 `libusb_fill_control_setup`、`libusb_fill_control_transfer`、`libusb_submit_transfer`、`libusb_cancel_transfer` | `ControlTransfer` 为同步调用。已有的异步读写接收 Bulk / Interrupt 端点。 | 增加 EP0 原生 overlapped 控制读写，分别接收 `Memory<byte>` 与 `ReadOnlyMemory<byte>`。设备查询、厂商命令和配置工具都可以等待和取消单笔请求。 |
| 第三批：配置描述符树 | `libusb_get_config_descriptor`、`libusb_get_active_config_descriptor`、`libusb_get_config_descriptor_by_value` | `ReadConfigurationDescriptor(byte descriptorIndex = 0)` 返回 `byte[]`，库内解析器已检查长度边界。`QueryEndpoints` 面向可执行 I/O 的接口。 | 新增配置描述符解析器，按接口号、备用设置值和端点地址遍历。保留未知及 class/vendor 描述符的原始字节。 |

### 第一批的候选签名

```csharp
// UsbDevice 上的候选成员
public UsbDeviceDescriptor ReadDeviceDescriptor();
public IReadOnlyList<ushort> ReadSupportedLanguageIds();
public string ReadStringDescriptor(byte descriptorIndex, ushort languageId);
```

`UsbDeviceDescriptor` 至少应包含 `VendorId`、`ProductId`、设备和 USB 规范版本（BCD）、设备类/子类/协议、EP0 包长字段、配置数、厂商名/产品名/序列号三个字符串索引。`iSerialNumber == 0` 表示设备未声明序列号，调用方可跳过这笔 I/O。建议将字符串索引 0 留给语言列表，普通字符串显式指定 LANGID，按返回长度校验并解码 UTF-16LE。将两个接口候选逐个打开读取序列号时，每个候选的打开或描述符读取都可能独立失败。物理设备的序列号也可能在其多个接口上相同，选择具体功能时再核对接口。[libusb 描述符实现](https://github.com/libusb/libusb/blob/v1.0.30/libusb/descriptor.c) · [Windows USB 字符串描述符](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/usb-string-descriptors)

### 第二批的候选签名

```csharp
// 方向由方法确定；type 表示 Standard / Class / Vendor，recipient 表示 USB 请求接收方。
public Task<int> ControlReadAsync(UsbRequestType type, UsbRequestRecipient recipient,
    byte request, ushort value, ushort index, Memory<byte> buffer,
    CancellationToken cancellationToken = default);
public Task<int> ControlWriteAsync(UsbRequestType type, UsbRequestRecipient recipient,
    byte request, ushort value, ushort index, ReadOnlyMemory<byte> buffer,
    CancellationToken cancellationToken = default);
```

空数据阶段可用 `ControlWriteAsync` 和 `ReadOnlyMemory<byte>.Empty`。`wLength` 由缓冲区长度产生，沿用现有 WinUSB 4 KiB 上限。结果返回实际字节数，原始任务到达终态后才可复用缓冲区。接纳先检查取消，已经投递的请求参与设备关闭排空。类型化参数由库编码成 `bmRequestType`。

复合设备要验证控制请求路由。设备和初始接口请求使用初始 WinUSB 句柄；对关联接口，建议由 `UsbInterface` 暴露相同入口并使用对应句柄，接口/端点接收方按 Windows 对 `wIndex` 的规则校验。标准 `SET_INTERFACE` 应进入已有的设置切换流程，覆盖端点代数更新与读取会话独占。验收用例应包括厂商 IN 短读、零数据 OUT、关联接口请求、在途取消和关闭时排空。[WinUsb_ControlTransfer](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_controltransfer) · [当前控制传输实现](../src/UsbSharp/UsbSharp/UsbDevice.cs)

### 第三批的对象边界

建议提供 `UsbConfigurationDescriptor.Parse(ReadOnlySpan<byte> bytes)`，可用于设备实读和离线回放。`device.ReadConfigurationDescriptor(index)` 继续提供原始字节。树中的端点是描述符快照，执行读写仍使用从打开会话取得的 `UsbEndpoint`。`descriptorIndex`（读取描述符用的索引）、`bConfigurationValue`（配置值）、`bAlternateSetting`（备用设置值）分别建模。第一批解析测试应包含复合设备、同接口多个备用设置、未知描述符和截断数据。[libusb 官方头文件](https://github.com/libusb/libusb/blob/v1.0.30/libusb/libusb.h) · [当前配置解析器](../src/UsbSharp/UsbSharp/Descriptors/UsbDescriptorParser.cs)

## 按实际设备用途追加

| 用途 | libusb 参照 | UsbSharp 建议 |
| --- | --- | --- |
| 区分同型号、无序列号的设备 | `libusb_get_port_numbers`、`libusb_get_parent` | 可选读取 Windows `LocationPaths` 供应用按物理位置选择。保留多个位置路径和属性缺失的情况。设备换口后位置可能变化。Windows 路径应以其本来格式交付。[Windows 设备位置路径](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/devpkey-device-locationpaths) |
| 诊断当前连接速率 | `libusb_get_device_speed` | 封装 `WinUsb_QueryDeviceInformation(DEVICE_SPEED)`；对 WinUSB 未区分或无法识别的速度使用未确定状态。设备描述符 `bcdUSB` 描述规范版本，连接速率应单独查询。[WinUsb_QueryDeviceInformation](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_querydeviceinformation) |
| 只监听目标型号 | `libusb_hotplug_register_callback` 支持 VID/PID/class 过滤 | 现有 `WatchAsync(Guid)`、VID/PID 快照枚举可扩展为过滤的监听。到达时保存匹配路径和连接代数，移除时用该记录匹配，避免依赖已经消失的设备属性。[libusb 热插拔声明](https://github.com/libusb/libusb/blob/v1.0.30/libusb/libusb.h) |
| USB 3.x 设备功能检测 | `libusb_get_bos_descriptor`、`libusb_get_ss_endpoint_companion_descriptor` | 在配置树之后增加 BOS 能力及 SuperSpeed 端点伴随描述符；未知能力保存原始字节。 |
| 分包传输超时后的进度 | `libusb_bulk_transfer` 通过返回状态和 `transferred` 分开报告，超时可能已有部分数据传输 | 当前 UsbSharp 成功返回字节数，失败使用 `UsbException`。有断点续传需求时，先对目标驱动实测哪些失败路径能给出可信字节数，再考虑含可选 `BytesTransferred` 的独立结果 API。重发设备命令时由上层协议判断副作用。[libusb 同步传输实现与契约](https://github.com/libusb/libusb/blob/v1.0.30/libusb/sync.c) |

## 现有覆盖与 Windows 后端边界

- `libusb_bulk_transfer`、`libusb_interrupt_transfer`、逐笔提交/取消，在 UsbSharp 对应同步/异步端点 I/O、令牌和设备排空。`libusb_clear_halt` 的用途由现有 `RecoverPipeAsync` 覆盖，后者还负责中止、排空以及可选的 IN 缓存清理。`libusb_set_interface_alt_setting` 的用途已有 `SetAlternateSettingAsync`。RAW_IO 在 UsbSharp 已是管道策略。
- `libusb_claim_interface` / `release_interface`、传输结构的分配释放和 `handle_events` 是 libusb 自身的所有权及事件调度模型。UsbSharp 以设备、接口对象和 `Task` 表达这些生命周期，持续读取的缓冲区借还遵循阶段 10 规范。
- `libusb_reset_device` 的设备级复位与端点复位作用域不同。复位整个设备、选择非首配置、分离内核驱动等操作受平台与驱动后端限制。UsbSharp 可保留已验证的管道恢复能力。等时传输若成为音视频设备需求，宜独立设计带逐包状态、实际长度和缓存生命周期的 API。Bulk Streams、设备内存分配及 POSIX `pollfd` 接入留给有对应后端和消费场景的设计。[libusb Windows 后端限制](https://github.com/libusb/libusb/wiki/Windows) · [WinUSB 后端实现](https://github.com/libusb/libusb/blob/v1.0.30/libusb/os/windows_winusb.c)
