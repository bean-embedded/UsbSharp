# UsbSharp 0.2.0-preview.1

一个 NuGet 包，纯 C#，无需 libusb、libudev 或额外的原生库。应用使用 .NET 11。通用目标 `net11.0` 在 Windows 上使用 WinUSB，在 Linux x64/glibc 上直接使用 usbfs。已有 Windows 应用可继续使用 `net11.0-windows` 和原 API。两个目标均支持可选的 Windows IOCP。

## 跨平台入门

```csharp
using UsbSharp;
using UsbSharp.Discovery;

static async Task<int> ReadOnceAsync(ushort vid, ushort pid, byte number, byte address,
    Memory<byte> buffer, CancellationToken cancellationToken)
{
    var matches = UsbDiscovery.Find(vid, pid);
    if (matches.Count != 1) throw new InvalidOperationException("请先选定唯一设备");
    await using var device = matches[0].Open();
    var claim = device.ClaimInterface(number);
    var input = claim.QueryActiveEndpoints().Single(e => e.IsIn && e.PipeId == address &&
        e.TransferType is UsbTransferType.Bulk or UsbTransferType.Interrupt);
    return await device.ReadAsync(input, buffer, cancellationToken);
}
```

- `UsbDeviceMatch` 只保存枚举快照。Windows 每条对应一个 WinUSB 功能，Linux 每条对应一个设备节点。打开时复核 VID/PID，同型号设备仍需应用自行选择。拔插后重新枚举。
- 在首次异步 I/O 前调用 `ReadActiveConfiguration()` 并声明所需的全部接口。参数为描述符的 `bInterfaceNumber`。重复声明返回同一视图，关闭设备时统一释放接口。Linux 要求节点可读写、内核支持断连后收割，不自动解绑驱动。请只为目标设备授予 udev 权限。
- `QueryActiveEndpoints()` 返回当前激活设置的不可变端点。切换用 `await claim.SetAlternateSettingAsync(7)`，参数是设置值。切换之后重新查询，不复用旧端点。切换失败也要丢弃旧快照，Linux 可显式重试或重开。
- 两端使用 `ReadAsync`、`WriteAsync`、`ReadWithProgressAsync` 和 `WriteWithProgressAsync`。数组、切片和可固定的自定义内存均借用至原任务结束。用户的 Pin/Unpin 应快速返回，禁止在 Unpin 中同步关闭本会话。取消令牌仅请求取消对应操作，完成可能先胜出。请观察最终结果后再归还缓冲区。
- 跨平台控制请求优先使用 `ControlReadAsync` / `ControlWriteAsync` 和 `UsbRequestRecipient.Device`，数据阶段上限 4096 B。Linux 控制传输需为 setup 与数据准备连续存储。跨平台代码使用专用接口切换 API。
- 通过 `UsbException.Error` 判断统一类别，结合 `NativeErrorSource`、`NativeErrorCode`、`Operation` 和 `PipeId` 排查原生原因。`LinuxErrno` 使用正数，`None` 对应无原生码。协议错误不单独认定为拔出。只有已确认的进度写入 `BytesTransferred`，未知为 null。调用者取消仍为携原令牌的 `OperationCanceledException`。
- Windows GUID 枚举、监听、位置路径、关联索引、同步管道、管道策略和持续读会话仅在 Windows 专用目标公开。下面的 Windows 示例保留原有用法。

## Windows 专用入口（net11.0-windows）

面向使用 Windows WinUSB 驱动的 .NET 11 程序。应用提供设备注册的**接口类 GUID**，或提供 **VID 和 PID**，从枚举结果选择目标，然后打开会话。库返回字节数，帧边界、超时后的业务重试和重连后的设备初始化由应用协议决定。

## 从发现到读写

| 调用方要做什么 | 本包提供的入口 | 对象由谁持有 |
| --- | --- | --- |
| 列出当前设备 | `UsbDeviceEnumerator.Enumerate(Guid)` 或 `Enumerate(ushort vendorId, ushort productId)` → `IReadOnlyList<UsbDeviceInfo>` | 快照只有接口路径和接口类 GUID。零个匹配是正常结果。 |
| 打开目标 | `info.Open()` → `UsbDevice`。已有接口路径可以传给 `UsbDevice.Open(string)` | 每次成功打开都产生独立会话，由调用方 `using` 或 `await using`。枚举成功后设备仍可能被拔出。 |
| 选择端点 | `device.QueryEndpoints()`，关联接口用 `device.GetAssociatedInterface(index).QueryEndpoints()` | `UsbInterface` 和 `UsbEndpoint` 都属于打开它们的会话。接口随设备关闭。 |
| 收发 Bulk / Interrupt | `device.Read`、`Write`、`ReadAsync`、`WriteAsync` 均接收 `UsbEndpoint` | 应用按协议匹配方向、传输类型和 `PipeId`。多接口下单凭端点地址不能标识会话及设置。 |
| 控制请求及描述符 | `ControlTransfer`、`ControlReadAsync` / `ControlWriteAsync`、`ReadDeviceDescriptor`、`ReadActiveConfiguration` | `ControlReadAsync` 和 `ControlWriteAsync` 支持按请求取消。数据阶段的 `Span<byte>` 和 setup 字段由调用方提供。 |
| 监听插拔或保持连接 | `UsbDeviceWatcher.WatchAsync`，可选 `UsbDeviceConnection.ApplyAsync` | 每次监听的连接代数独立。按顺序将通知交给 connection，它拥有并关闭返回的会话。 |
| 配置和恢复 | `Get/SetPipeTimeoutMilliseconds`、`Get/SetPipePolicy`、`GetMaximumTransferSizeBytes`、`SetAlternateSettingAsync`、`AbortPipeAsync`、`RecoverPipeAsync` | 改变备用设置后重新查询该接口的端点。拔插重开后重新查询全部端点。 |

只知道 VID 和 PID 时，可以直接枚举 WinUSB 接口。两个参数均为 16 位无符号数，必须同时匹配。每条结果对应一个接口路径，同型号设备和复合设备的多个 WinUSB 功能都可能产生多条结果。`InterfaceClassGuid` 为通用 WinUSB 接口类 GUID。只有厂商接口类可见时，可使用原有 GUID 重载。

```csharp
var matches = UsbDeviceEnumerator.Enumerate(vendorId: 0x34B7, productId: 0x6877);
```

控制台示例可运行 `dotnet run --project samples/UsbSharp.Console -- enumerate 34B7 6877`。枚举直接读取 Windows 定义的两个接口属性。[Windows SDK 属性键定义](https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/propkey.h) · [SetupDiGetDeviceInterfacePropertyW](https://learn.microsoft.com/windows/win32/api/setupapi/nf-setupapi-setupdigetdeviceinterfacepropertyw)

例如，应用已经选定设备和初始接口，并从设备协议得知接收端点地址时，可以这样完成一次读取。`inputAddress` 由调用方传入，同一函数可用于不同板卡。

```csharp
using UsbSharp;
using UsbSharp.Discovery;

// 列表供应用按自身规则选择，枚举过程不会打开任何设备。
static IReadOnlyList<UsbDeviceInfo> List(Guid interfaceClass) =>
    UsbDeviceEnumerator.Enumerate(interfaceClass);

static async Task<int> ReadOnceAsync(UsbDeviceInfo info, byte inputAddress,
    Memory<byte> destination, CancellationToken token)
{
    await using var device = info.Open();
    var endpoint = device.QueryEndpoints().Single(e => e.IsIn &&
        e.TransferType == UsbTransferType.Bulk && e.PipeId == inputAddress);
    return await device.ReadAsync(endpoint, destination, token);
}
```

上例用于一次性读取。连续收发时，在循环外打开设备并选取端点，再逐笔提交。`QueryEndpoints()` 默认查询备用设置索引 0，传输要求该端点对应的设置当前已激活。关联接口的端点也交给同一个 `UsbDevice` 读写。

## 普通异步管道的 Windows 线程池完成方式

应用可在打开设备前调用 `AppContext.SetSwitch("UsbSharp.WinUsb.UseThreadPoolIo", true)`，也可在应用的 `runtimeconfig.json` 的 `runtimeOptions.configProperties` 中把同名布尔值设为 `true`。新打开的会话通过 Windows 线程池处理 `UsbDevice.ReadAsync` 和 `WriteAsync` 的完成包。默认会话使用事件池。

成功完成包携带实际字节数。会话在解除缓冲区固定、退出设备在途计数和释放请求锁后发布结果。允许同步执行的任务续体可以在 Windows 工作线程上直接运行。应用如需特定线程，应使用自己的调度器或同步上下文。原生失败、取消、驱动超时及其部分字节数继续通过 WinUSB 终态查询处理。

## 单笔传输的契约

| 调用 | 缓冲区 | 完成时可以依赖的行为 |
| --- | --- | --- |
| `Read(endpoint, Span<byte>)` / `Write(endpoint, ReadOnlySpan<byte>)` | 借用到同步返回 | 返回实际字节数。读取只处理 `buffer[..count]`，短写由上层协议决定如何处理。 |
| `ReadAsync(endpoint, Memory<byte>, token)` / `WriteAsync(endpoint, ReadOnlyMemory<byte>, token)` | 借用到原始 `Task<int>` 完成，可省略令牌 | 正常返回实际字节数。并发请求使用互不重叠的区域。任务结束前不能使用接收区、修改发送区或把任一缓冲区归池。 |
| `ControlTransfer(requestType, request, value, index, Span<byte>)` | 同步借用，长度决定 `wLength` | 请求类型的方向位决定读写。无数据阶段传 `Span<byte>.Empty`。 |

- 空读通过端点校验后返回 `0`。空写会提交零长度传输。成功短读或零长度结果都应交给协议层解释。
- 取消令牌请求中止这一笔 I/O。若完成赢得竞争，仍可能成功。取消后的缓冲区复用以**原始任务结束**为准。管道驱动超时可通过 `SetPipeTimeoutMilliseconds` 设置，调用方单独使用 `WaitAsync(timeout)` 只限制自己的等待。[Windows 取消 I/O](https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex)
- 参数、端点方向和所属会话错误可在提交时抛出 `ArgumentException`。已失效的设置快照会抛 `InvalidOperationException`，等时端点读写会抛 `NotSupportedException`。原生失败通过 `UsbException.Operation`、`NativeErrorCode` 和可空的 `PipeId` 定位。断连的具体 Win32 码由驱动返回。调用方的 `try` 应覆盖调用和 `await`。
- `IsDisposed` 表示关闭已开始。`DisposeAsync` 停止接纳、请求取消、排空原生 I/O 并释放句柄，驱动到达终态前可能持续等待。`Dispose` 同步等待同一过程。需要逐笔结果时还应观察各自的传输任务。
- `WatchAsync` 通过 `await foreach` 交付通知。`Present` 表示枚举时已在场，`Removed` 和 `Invalidated` 都应结束旧代连接。同一路径再次到达时，从新会话取得端点。连接对象返回的 `UsbDevice` 由连接对象统一释放。

## 持续读取会话

从本地包 `0.1.0-preview.3` 起，可用 `UsbReadSession` 和 `UsbReadBlock` 按序读取数据。完整契约见仓库中的 `docs/阶段10-API规范.md`。

| 入口 | 调用约定 |
| --- | --- |
| `device.OpenReadSession(endpoint, blockSize, depth)` | 独占当前设置的一个 Bulk / Interrupt IN 端点，深度 1–4，每会话数据缓冲区合计最多 64 MiB。第一次有效领取启动预读。 |
| `await reader.ReadAsync(cancellationToken)` | 单消费者按提交顺序领取成功块。令牌只取消本次领取，取消胜出时下次仍可领取队首。 |
| `block.Data` 与 `block.Dispose()` | 只读数据可以跨 `await` 使用。块及其副本共享一次归还。 |
| `await reader.DisposeAsync()` | 停止重投并排空已接纳的原生请求。持块期间可以关闭会话或设备，已交付的数据在归还前保持有效。 |

## 从本地包运行

在仓库根目录执行 `./scripts/verify-package.ps1`。脚本用 Release 构建包，创建仓库外的控制台项目，以 `PackageReference` 从独立的本地源还原，在 Windows 上编译并运行接口枚举。控制台输出包括包路径、所用资产和示例目录。指定 `-InterfaceClass <GUID>` 可枚举自己的设备接口。恰好有一个匹配设备时，可加 `-Inspect` 打开它并打印初始接口的设置 0 端点。
