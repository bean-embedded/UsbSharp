# UsbSharp

使用 C# 调用 Windows 系统 WinUSB API 的 USB 库，目标是支持同步/异步传输、设备发现、热插拔和可测量的性能优化。

阶段 03 的同步基础代码已完成：设备接口枚举、打开和释放、端点查询、描述符读取、同步控制传输及 Bulk/Interrupt 管道读写。阶段 04 已提供 Bulk/Interrupt 管道的 `ReadAsync` 和 `WriteAsync`，并接入事件等待和设备关闭排空。

需要 Windows 和 .NET 11 SDK。库、示例和测试统一使用 `net11.0-windows`，不依赖第三方包。

`global.json` 以 11.0.100 为 SDK 基线，允许使用更新的 11.0 正式版 SDK。默认优先查找仓库内 `.dotnet/`，再查找 dotnet 主机安装的 SDK；私有工具目录不提交到 Git。

参考：[global.json 的 SDK 版本和搜索路径规则](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json)。

使用本地 NuGet 包时，请参阅[阶段 10 公开 API 设计及持续读取草案](docs/公开API.md)。

## 当前用法

```csharp
using UsbSharp;
using UsbSharp.Discovery;

// 使用设备固件/INF 注册的设备接口类 GUID。
Guid interfaceClass = new("替换为实际设备接口类 GUID");
IReadOnlyList<UsbDeviceInfo> devices = UsbDeviceEnumerator.Enumerate(interfaceClass);

foreach (UsbDeviceInfo info in devices)
{
    using UsbDevice device = info.Open();
    Console.WriteLine(device.DevicePath);
}
```

枚举返回已存在接口的信息快照，不打开设备。GUID 决定枚举范围；返回路径并不表示该接口一定使用 WinUSB。Open 要求路径由 WinUSB 驱动支持，失败时抛出携带操作名和原生错误码的 `UsbException`。

参考：[SetupDiGetClassDevsW](https://learn.microsoft.com/en-us/windows/win32/api/setupapi/nf-setupapi-setupdigetclassdevsw)、[WinUsb_Initialize](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_initialize)。

## 同步控制传输

```csharp
// device 是上文已打开的 UsbDevice。GET_STATUS 是标准设备请求。
Span<byte> status = stackalloc byte[2];
int actual = device.ControlTransfer(
    requestType: 0x80, // IN、标准请求、接收者为设备。
    request: 0x00,     // GET_STATUS。
    value: 0,
    index: 0,
    buffer: status);
Console.WriteLine(Convert.ToHexString(status[..actual]));
```

`requestType` 的 bit 7 决定方向：1 为 IN，系统向缓冲区写入；0 为 OUT，系统读取缓冲区发送。`wLength` 自动取缓冲区长度，最多 4096 字节；没有数据阶段时传 `Span<byte>.Empty`。返回值是实际传输长度，调用方无需使用 unsafe。本方法使用初始接口句柄，接口请求的 wIndex 低字节由 WinUSB 按句柄设置，其他字段应按设备协议提供。

控制传输会阻塞调用线程，关闭和其他操作的投递需要等这笔控制传输返回。控制传输的异步、取消和超时控制将在后续阶段增加。更多参数解释、OUT 示例和测试范围见 [开发进度](docs/开发进度.md#阶段-03-第三批同步控制传输)。

参考：[WinUsb_ControlTransfer](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_controltransfer)、[WINUSB_SETUP_PACKET](https://learn.microsoft.com/en-us/windows/win32/api/winusb/ns-winusb-winusb_setup_packet)。

## 关联接口

对于同一 WinUSB 功能中的多个接口，可以按关联索引获取接口，再查询它的端点。`0` 表示第一个关联接口。`InterfaceNumber` 返回描述符里的 `bInterfaceNumber`。

```csharp
UsbInterface associated = device.GetAssociatedInterface(0);
Console.WriteLine($"接口号 {associated.InterfaceNumber}");
foreach (UsbEndpoint endpoint in associated.QueryEndpoints())
    Console.WriteLine($"端点 0x{endpoint.PipeId:X2}，类型 {endpoint.TransferType}");
```

将查询到的 Bulk/Interrupt 端点传给 `device.ReadAsync`、`WriteAsync` 或同步读写方法即可。一个 `UsbDevice` 负责释放它获取的所有接口。重复获取同一索引会复用已有接口。[关联接口示例与句柄说明](docs/开发进度.md#阶段-06-第一批关联接口的获取与管道读写)

## 切换接口的备用设置

`UsbDevice.SetAlternateSettingAsync` 切换初始接口，`UsbInterface.SetAlternateSettingAsync` 切换对应的关联接口。方法接收描述符里的 `bAlternateSetting` 值。切换开始后，原先从该接口查询到的端点快照失效。

```csharp
// 示例固件的设置索引 1 对应 bAlternateSetting = 4。
UsbInterface stream = device.GetAssociatedInterface(0);
await stream.SetAlternateSettingAsync(4);
var endpoints = stream.QueryEndpoints(alternateSettingIndex: 1);
```

切换会中止目标接口有在途请求的管道，等待这些请求收尾，再向 WinUSB 设置新值。传输任务分别报告各自的实际结果。其他接口可在此期间继续传输。[切换示例、并发及错误约定](docs/开发进度.md#阶段-06-第二批接口备用设置切换)

## 同步管道读写

```csharp
// 假设初始接口当前激活首个设置，固件提供 0x81 IN 和 0x02 OUT；按实际协议选择端点。
var endpoints = device.QueryEndpoints();
UsbEndpoint input = endpoints.Single(endpoint => endpoint.PipeId == 0x81);
UsbEndpoint output = endpoints.Single(endpoint => endpoint.PipeId == 0x02);

ReadOnlySpan<byte> command = [0x10, 0x20, 0x30];
int sent = device.Write(output, command);
if (sent != command.Length)
    throw new IOException($"只发送了 {sent}/{command.Length} 字节。");

// 只有在固件协议约定会返回数据时才发起读取。
Span<byte> reply = stackalloc byte[512];
int received = device.Read(input, reply);
Console.WriteLine(Convert.ToHexString(reply[..received]));
```

`Read` 使用可写 Span，`Write` 使用 ReadOnlySpan，返回实际字节数。仅支持当前打开会话、当前激活设置的 Bulk/Interrupt 端点；端点快照不能跨设备、跨打开会话复用。每次读写校验当前设置值，不会因为查询了其他设置就将其激活。

空读取校验后直接返回 0；空写入仍提交零长度写请求。传输缓冲区不受控制传输的 4096 字节限制，封装不自动填满、不补发，也不改变管道策略。同步读写会阻塞调用线程。在同一会话里，一个线程可以等待 IN 应答，另一个线程可以向 OUT 提交命令。关闭会取消仍在途的管道请求。可在提交读写前设置管道超时。详细行为和错误类型见 [开发进度](docs/开发进度.md#阶段-03-第四批同步管道读写)。

参考：[WinUsb_ReadPipe](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_readpipe)、[WinUsb_WritePipe](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_writepipe)、[WinUsb_GetCurrentAlternateSetting](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_getcurrentalternatesetting)。

## 异步管道读写

```csharp
// 使用上文按设备协议选出的 output、input 和已打开的 device。
ReadOnlyMemory<byte> command = new byte[] { 0x10, 0x20, 0x30 };
int sent = await device.WriteAsync(output, command);
if (sent != command.Length)
    throw new IOException($"只发送了 {sent}/{command.Length} 字节。");

// 在设备协议约定返回数据时读取。
Memory<byte> reply = new byte[512];
int received = await device.ReadAsync(input, reply);
Console.WriteLine(Convert.ToHexString(reply.Span[..received]));
```

`ReadAsync` 接收 `Memory<byte>`，`WriteAsync` 接收 `ReadOnlyMemory<byte>`。返回值为实际传输长度，空读校验后返回 0，空写仍提交零长度请求。请等原始传输任务进入终态后再复用或归还缓冲区，发送数据在此期间须保持不变。带 `CancellationToken` 的重载只请求取消该笔传输。若 Windows 已正常完成传输，仍返回实际字节数。

```csharp
// 传入上层操作的令牌，例如界面的“停止接收”按钮对应的令牌。
int count = await device.ReadAsync(input, reply, cancellationToken);
```

令牌在调用前已取消时，方法直接返回已取消的任务。在途定向取消被接受且 Windows 最终报告 `ERROR_OPERATION_ABORTED` 时，`await` 抛出带原令牌的 `OperationCanceledException`。使用池化内存时，请等待这个 `ReadAsync` 或 `WriteAsync` 任务结束再归还。完整的取消竞争与错误约定见[开发进度](docs/开发进度.md#阶段-05-第一批逐请求取消)。

参考 [WinUsb_GetOverlappedResult](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_getoverlappedresult) 和 [.NET Memory<T> 异步使用规则](https://learn.microsoft.com/en-us/dotnet/standard/memory-and-spans/memory-t-usage-guidelines)。

## 布尔管道策略和 STALL 恢复

在指定端点空闲时，使用 `GetPipePolicy` / `SetPipePolicy` 读取或设置一字节策略。例如，固件使用短包标记消息结束时，可以在 OUT 管道启用 `ShortPacketTerminate`。IN 管道启用 `RawIo` 后，库会在投递前校验完整包长和最大传输长度。

```csharp
device.SetPipePolicy(output, UsbBooleanPipePolicy.ShortPacketTerminate, true);
bool enabled = device.GetPipePolicy(output, UsbBooleanPipePolicy.ShortPacketTerminate);
```

应用检测到需要恢复管道时，先暂停该端点的数据生产者，再调用 `RecoverPipeAsync`。它会中止并排空该管道的活动请求，然后复位端点。默认保留缓存，只有 IN 管道显式传入 `flushBufferedInput: true` 才会丢弃缓存。原传输任务分别报告结果，应用按固件协议恢复消息边界后再继续收发。若只需中止和排空，可以使用 `AbortPipeAsync`。[阶段 06 收尾与板卡验收](docs/开发进度.md#阶段-06-收尾)

## 查询管道最大传输长度

`GetMaximumTransferSizeBytes` 查询 WinUSB 为当前 Bulk 或 Interrupt 管道报告的最大传输字节数。`UsbEndpoint.MaximumPacketSize` 来自端点描述符，表示单个 USB 数据包的最大字节数。

```csharp
uint transferBytes = device.GetMaximumTransferSizeBytes(input);
Console.WriteLine($"端点 0x{input.PipeId:X2}：包长 {input.MaximumPacketSize} 字节，最大传输长度 {transferBytes} 字节");
```

[WinUSB 管道策略说明](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/winusb-functions-for-pipe-policy-modification) · [实现与测试](docs/开发进度.md#阶段-06-第三批查询管道最大传输长度)

## 管道传输超时

```csharp
// input 是从本会话查询到的 Bulk 或 Interrupt 端点。
device.SetPipeTimeoutMilliseconds(input, 1500);
uint current = device.GetPipeTimeoutMilliseconds(input);
```

超时按管道配置，对该管道的同步和异步传输生效。驱动使用毫秒计时，`0` 表示禁用这项超时。请求在 WinUSB 队列里停留的时间另计。驱动报告 `ERROR_SEM_TIMEOUT`（121）时，`UsbException.NativeErrorCode` 保留该值。[WinUSB 管道策略](https://learn.microsoft.com/en-us/windows-hardware/drivers/usbcon/winusb-functions-for-pipe-policy-modification) · [WinUsb_ReadPipe 返回值](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_readpipe)

调用方通过 `transfer.WaitAsync(duration)` 给本次等待设定时限。若收到 `TimeoutException`，原始 `transfer` 仍可能在用缓冲区。需要到期后取消单笔传输时，可将带 `CancelAfter` 的令牌传给 `ReadAsync` 或 `WriteAsync`，并等待原始任务结束再归还缓冲区。[示例与错误约定](docs/开发进度.md#阶段-05-第二批管道传输超时)

## 关闭设备

使用自定义 `MemoryManager<byte>` 时，`Unpin()` 返回后，请求才能退出排空计数。在回调内直接调用所属设备的 `Dispose()` 会抛出 `InvalidOperationException`。需要关闭设备时可以在回调内发起 `DisposeAsync()`，将返回值交给回调外的调用者等待。

`UsbDevice` 支持 `IDisposable` 和 `IAsyncDisposable`，可以使用 `using` 或 `await using`。关闭顺序为：停止接纳 → 对本会话文件调用 CancelIoEx → 等待全部请求及其资源收尾 → WinUsb_Free → 关闭文件。同步和异步管道读写都参与排空。同步调用者也应处理关闭中止读取或写入时返回的 `UsbException`（Win32 错误 995）。

`IsDisposed` 为 true 表示已经停止接纳新操作；`Dispose` 返回或 `DisposeAsync` 完成才表示关闭流程结束。并发和重复关闭共用一次收尾；关闭错误也由后续调用继续观察。请求自己的传输错误由请求 Task 报告，不会仅因请求被取消而使设备关闭失败。

取消未找到在途 I/O（ERROR_NOT_FOUND）时仍等待收尾；其他取消错误在排空和释放后报告。若驱动一直不结束请求，关闭也会持续等待，以保留原生仍可能访问的内存和句柄。`DisposeAsync` 异步等待排空，但获取生命周期锁仍可能等待同步控制传输或描述符查询完成。

参考：[CancelIoEx 的取消及完成约定](https://learn.microsoft.com/en-us/windows/win32/api/ioapiset/nf-ioapiset-cancelioex)、[实现异步释放和 await using](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/implementing-disposeasync)。内部对接示例及无硬件测试见 [开发进度](docs/开发进度.md#阶段-04-第三批设备请求接纳与关闭排空)。

## 构建和测试

在仓库根目录执行：

```powershell
./scripts/verify.ps1
# 本机额外装有 x86 .NET 11 运行时时：
./scripts/verify.ps1 -IncludeX86
```

测试工程是无需第三方测试包的控制台回归程序，失败时返回非零退出码。它直接引用正式库，包含 ABI、DLL 导出、资源回滚、枚举、端点查询、描述符、控制传输、管道读写、内部异步请求、事件等待和设备关闭排空测试。运行真实 Windows SetupAPI 枚举、普通文件的初始化失败路径、overlapped 文件读取，以及命名管道的挂起读取、CancelIoEx 和设备关闭排空；USB 传输用替换原生调用的方式测试，不打开真实 USB 设备进行传输。GitHub Actions 执行同一验证脚本。

x86 验证优先使用仓库内 `.dotnet-x86/dotnet.exe`，否则使用系统安装的 x86 dotnet；两者都需要具备 .NET 11 x86 运行时。

## 控制台示例

```powershell
dotnet run --project samples/UsbSharp.Console -- enumerate '实际设备接口类 GUID'
dotnet run --project samples/UsbSharp.Console -- open '实际设备接口路径'
```

`open` 打开并释放指定接口，`pipes` 列出初始接口的端点。

### 无窗口热插拔监听

`watch <设备接口类 GUID> [秒]` 启动时列出已连接的设备，随后打印每次变化和连接编号。省略秒数时可按 Ctrl+C 结束。用 DM-USB2CANFD-S 验证启动与退出可以直接执行以下命令，板卡保持连接即可。

```powershell
dotnet run -c Release --project samples/UsbSharp.Console -- watch cdb3b5ad-293b-4663-aa36-1aae46463776 5
```

库调用入口是 `UsbDeviceWatcher.WatchAsync`。首次发现的板卡显示 `Present #1`，移除后显示 `Removed #1`，重新插入时显示带新编号的 `Arrived`。[事件与重扫约定](docs/开发进度.md#阶段-07-第一批无窗口设备接口监听)

要同时验证设备会话和挂起读取，可在接着单块 DM-USB2CANFD-S 时运行：

```powershell
dotnet run -c Release --project samples/UsbSharp.Console -- usb2canfd-watch 5
```

每次连接会查询版本和能力，然后在 `0x82` 提交一次异步读取。5 秒到期或按 Ctrl+C 时，示例会关闭会话并打印读取结果。省略秒数可持续监听并在同一路径重插后复测。已知设备路径时可用 `usb2canfd-watch 60 '设备接口路径'` 在板卡接入前启动。[连接编号与会话释放](docs/开发进度.md#阶段-07-第二批按连接编号释放和重开会话)

### USB2CANFD-S 真机 Bulk 测试

在 Windows 上接好单路 `DM-USB2CANFD-S`（`34B7:6877`，WinUSB），关闭正在使用模块的上位机。在仓库根目录运行下面的命令。测试只查询模块自身，不需要接 CAN 总线。

```powershell
dotnet run -c Release --project samples/UsbSharp.Console -- usb2canfd-bulk
```

板卡命令自动查找新旧两种接口。接入多台时，用 `enumerate <接口类 GUID>` 列出路径，再将选中的完整路径传给 `usb2canfd-bulk`。本机 AUS 2.0.2 的接口类为 `cdb3b5ad-293b-4663-aa36-1aae46463776`，AUS 2.0.0 为 `1d4b2365-4749-48ea-b38a-7c6fdddd7e26`。

示例在关联接口 1 的 `0x02` 发一条查询，在 `0x82` 收到并校验对应应答后才发下一条。每笔查询限时 3 秒。`PASS` 表示已核对实际收发长度、帧头尾、命令号、ACK、CRC 和业务载荷。两笔均通过时退出码为 `0`。

2026-12-02 在 x64 和 x86 进程中分别运行了上述查询。两次结果一致，两个方向的最大包长均为 512 B。

| 查询 | UsbSharp API | OUT / IN 实际字节数 | 模块返回值 |
|---|---|---|---|
| `GET_VERSION`（6） | `Write` / `Read` | 7 / 42 | `AUS 2.0.0`，构建 `386297c` |
| `GET_MODULE_INFO`（22） | `WriteAsync` / `ReadAsync` | 7 / 79 | 1 通道，能力位 `0x0001`，CAN 时钟 80 MHz |

本例覆盖 USB 上承载控制协议的 Bulk 管道。接口 2 的 CAN 帧收发与 echo 需另行验证。

协议依据为《USB2CANFD_S 控制协议与帧协议清单》第 1、2 节。相关代码见[真机测试](samples/UsbSharp.Console/Usb2CanFdBulkSample.cs)和[控制帧编解码](samples/UsbSharp.Console/Usb2CanFdProtocol.cs)。

### 持续 Bulk IN 读取

`stream-in` 按提交顺序处理完成的数据块。每个读取槽租一块缓冲区，消费回调可以在 `await` 期间借用本次实际返回的切片。回调结束后，同一个槽才会提交下一笔读取。需要在回调之外保留数据时，在回调结束前复制。读取深度同时限制在途请求与等待消费的数据块总数。

下面用 DM-USB2CANFD-S 的 `0x83` 状态端点运行 5 秒。前一条命令列出板卡接口路径，将它填入第二条命令。板卡只有在已建立固件状态会话时才会上报数据，端点空闲时命令会在到期后正常退出。

```powershell
dotnet run -c Release --project samples/UsbSharp.Console -- enumerate cdb3b5ad-293b-4663-aa36-1aae46463776
dotnet run -c Release --project samples/UsbSharp.Console -- stream-in '实际设备接口路径' initial 83 512 4 5
```

可以独立复测两槽流水读取。用例在 `0x82` 上接收并校验三条只读版本应答，然后取消挂起的读取。

```powershell
dotnet run -c Release --project tests/UsbSharp.Tests -- --usb2canfd-stream
```

## Bulk IN 性能基准

在仓库根目录执行以下命令，可以在 DM-USB2CANFD-S 上核对短包计数。该用例用两个独立的缓冲区提交读取，再发送一次只读版本查询。它校验应答 CRC，并核对计入的字节数。

```powershell
dotnet run -c Release --project tests/UsbSharp.Tests -- --usb2canfd-benchmark
```

单路 DM-USB2CANFD-S 可直接使用 CAN0 外部回环产生持续输入。在独占使用的测试模块上运行下列命令。外部回环会向 CAN 线上发送标准 ID `0x123` 的测试帧。

```powershell
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- usb2canfd-loopback 30 14
```

`30` 是测量秒数，`14` 是允许发送序号领先最新回读序号的最大帧数。命令建立新的 credit 会话，保留仲裁段位定时，在 80 MHz 板卡上使用 5 Mbit/s 数据段。每帧载荷 64 B，程序核对回传序号、载荷和设备计数。结束时恢复原通道模式、位定时、使能状态及看门狗设置。输出中 `UsbInMiBps` 和 `UsbOutMiBps` 统计两个数据端点的字节，`CanPayloadMiBps` 只统计已校验的 CAN 载荷。[实测记录](docs/开发进度.md#阶段-08-第二批can-fd-外部回环持续吞吐)

可用同一个回环测试比较 `RAW_IO` 和原生 libusb。开关仅作用于 `0x81`。指定 DLL 路径时，测试程序直接调用原生 libusb 异步 API。此模式使用 [libusb 1.0.30 官方发行包](https://github.com/libusb/libusb/releases/tag/v1.0.30)，请解压并选择与 .NET 进程架构一致的 DLL，例如 x64 的 `VS2022/MS64/dll/libusb-1.0.dll`。

```powershell
$libusb = 'artifacts/libusb-1.0.30/VS2022/MS64/dll/libusb-1.0.dll'
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- usb2canfd-loopback 10 14 raw-off
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- usb2canfd-loopback 10 14 raw-on
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- usb2canfd-loopback 10 14 raw-off $libusb
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- usb2canfd-loopback 10 14 raw-on $libusb
```

每次运行先完成上一组，再运行下一组。[测量口径和实测结果](docs/开发进度.md#阶段-08-第四批raw_io-和原生-libusb-对照)

测量持续输入时，先让固件或 CAN 对端提供数据，再运行通用基准。参数依次为设备接口路径、关联接口索引（初始接口填 `initial`）、十六进制端点地址、块字节数、并发深度和测量秒数。以下示例读取该板接口 2 的 CAN 数据端点 `0x81`。

```powershell
dotnet run -c Release --project benchmarks/UsbSharp.Benchmarks -- '设备接口路径' 1 81 4096 4 10
```

程序预热 1 秒，排空预热请求后再开始测量，输出一份 JSON。窗口内每次成功的短读按实际字节数累计，零字节读取另行计数。延迟从调用 `ReadAsync` 到调用方观察到完成为止，每个槽最多保留前 4096 次样本。输入空闲时吞吐为 0，延迟分位数为 `null`。测量口径及板卡记录见[阶段 08 开发进度](docs/开发进度.md#阶段-08-第一批bulk-in-基准)。

[C + 原生 libusb 回环基准](benchmarks/libusb-c/README.md)提供独立的 C 程序及实机结果。

开发进度、测试范围与下一阶段任务见 [开发进度](docs/开发进度.md)。
