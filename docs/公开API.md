# UsbSharp 公开 API 设计（本地预览版）

面向使用 Windows WinUSB 驱动的 .NET 11 程序。应用提供设备注册的**接口类 GUID**，或提供 **VID 和 PID**，从枚举结果选择目标，然后打开会话。库返回字节数，帧边界、超时后的业务重试和重连后的设备初始化由应用协议决定。

## 从发现到读写

| 调用方要做什么 | 本包提供的入口 | 对象由谁持有 |
| --- | --- | --- |
| 列出当前设备 | `UsbDeviceEnumerator.Enumerate(Guid)` 或 `Enumerate(ushort vendorId, ushort productId)` → `IReadOnlyList<UsbDeviceInfo>` | 快照只有接口路径和接口类 GUID。零个匹配是正常结果。 |
| 打开目标 | `info.Open()` → `UsbDevice`。已有接口路径可以传给 `UsbDevice.Open(string)` | 每次成功打开都产生独立会话，由调用方 `using` 或 `await using`。枚举成功后设备仍可能被拔出。 |
| 选择端点 | `device.QueryEndpoints()`，关联接口用 `device.GetAssociatedInterface(index).QueryEndpoints()` | `UsbInterface` 和 `UsbEndpoint` 都属于打开它们的会话。接口随设备关闭。 |
| 收发 Bulk / Interrupt | `device.Read`、`Write`、`ReadAsync`、`WriteAsync` 均接收 `UsbEndpoint` | 应用按协议匹配方向、传输类型和 `PipeId`。多接口下单凭端点地址不能标识会话及设置。 |
| 控制请求及描述符 | `ControlTransfer`、`ReadDescriptor`、`ReadConfigurationDescriptor` | 控制传输是同步调用。数据阶段的 `Span<byte>` 和 setup 字段由调用方提供。 |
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

## 待评审的持续读取 API（尚未随包提供）

单笔 API 继续支持调用方提供缓冲区。对长期并发读取，建议由会话持有固定数量的缓冲区，调用方领取并归还已完成的数据块。以下为候选调用形式。

```csharp
await using var reader = device.OpenReadSession(endpoint, blockSize: 4096, depth: 4);
while (!stop.IsCancellationRequested)
{
    using var block = await reader.ReadAsync(stop);
    Consume(block.Data.Span); // ReadOnlyMemory<byte>，长度等于本次实际读取字节数
} // 归还这一块，允许该槽再次提交
```

| 待实现的签名 | 拟定的调用约定 |
| --- | --- |
| `UsbReadSession UsbDevice.OpenReadSession(UsbEndpoint endpoint, int blockSize, int depth)` | 支持当前会话上的 Bulk / Interrupt IN。调用方显式指定正整数容量和深度，库按端点能力校验。同一 IN 端点同时只允许一个读取会话，普通读取也不能与它争用数据。其他端点可独立收发。父设备关闭时必须停止子会话。 |
| `ValueTask<UsbReadBlock> UsbReadSession.ReadAsync(CancellationToken token = default)` | 单消费者，每次等待只消费一次。成功块按提交顺序交付。该令牌取消本次领取，未领取的数据保持可读，关闭会话才停止原生读取。任意槽的原生失败应唤醒等待读取者，保留首次故障并启动整组排空。 |
| `ReadOnlyMemory<byte> UsbReadBlock.Data` / `void Dispose()` | 只读区在归还前有效。所有块都被领走时暂停重投，归还后恢复。重复归还或旧代数归还不能使同一槽重投两次。 |
| `ValueTask UsbReadSession.DisposeAsync()` | 停止重投并等待已接纳的原生请求收尾。已交给调用方的数据块保持可读，直到各自归还才释放相应存储。这样持块关闭也有确定的退出路径。 |

公开前需用消费端检验持块关闭、取消领取后再次读取、单槽失败和迟到归还。用相同负载同时记录调用方领取与归还的分配、CPU、吞吐和 P99，再决定块的具体表示。阶段 09 仍有四笔在途读取时物理拔插的验收待执行。

## 从本地包运行

在仓库根目录执行 `./scripts/verify-package.ps1`。脚本用 Release 构建包，创建仓库外的控制台项目，以 `PackageReference` 从独立的本地源还原，在 Windows 上编译并运行接口枚举。控制台输出包括包路径、所用资产和示例目录。指定 `-InterfaceClass <GUID>` 可枚举自己的设备接口。恰好有一个匹配设备时，可加 `-Inspect` 打开它并打印初始接口的设置 0 端点。
