# 阶段 11 · L3 跨平台 API 评审稿

> 这是 #89 的历史设计记录。已批准的接口现已进入正式项目，最新用法和支持范围见[公开 API](公开API.md)。以下源代码链接指向当前回归项目，历史原型见提交 `884b99d`。

**评审范围**为发现、按接口号声明、当前端点、异步收发和备用设置切换。当前代码是[不可打包的契约样例](../tests/UsbSharp.Portable.Contract/UsbSharp.Portable.Contract.csproj)。Windows 现有项目和 `0.1.0-preview.5` 包均未更改。文中标为「提议」的内容还没有进入发行库。

## 1. 调用方如何用

下面是拟提供的公共入口。发现结果仅含身份快照。打开后按设备描述符的接口号领取会话视图，取出当前激活的端点，再沿用 `UsbDevice` 的读写方法。

```csharp
using UsbSharp;
using UsbSharp.Discovery;

// 示例要求只有一台匹配设备；实际应用应处理无匹配和多匹配。
static async Task<int> ReadOnceAsync(ushort vid, ushort pid, byte interfaceNumber,
    byte inputAddress, Memory<byte> destination, CancellationToken stop)
{
    var match = UsbDiscovery.Find(vid, pid).Single();
    await using var device = match.Open();
    var claim = device.ClaimInterface(interfaceNumber);
    var input = claim.QueryActiveEndpoints().Single(e =>
        e.PipeId == inputAddress && e.IsIn &&
        e.TransferType is UsbTransferType.Bulk or UsbTransferType.Interrupt);
    return await device.ReadAsync(input, destination, stop);
}
```

持续传输时只打开、声明一次。切换后必须重新取得端点，即使切回同一个设置或地址相同。先前启动的请求要分别观察其结果。

```csharp
await claim.SetAlternateSettingAsync(settingNumber: 7);
var endpoints = claim.QueryActiveEndpoints();
```

完整的双向示例见 [Consumer.cs](../tests/UsbSharp.Portable.Contract/Consumer.cs)。里面的命令字、PID、端点地址、CRC 属于测试设备协议。普通应用不需要链接测试工程。

## 2. 建议批准的公共面

下表是拟新增的全部首批入口。构造函数保持内部可见，用户不能自行拼出有效端点、声明令牌或路径身份。用户只负责释放设备。

| 类型 | 成员 | 语义 |
|---|---|---|
| `UsbSharp.Discovery.UsbDiscovery` | `static IReadOnlyList<UsbDeviceMatch> Find(ushort vendorId, ushort productId)` | 精确匹配两个 ID，不打开设备。无匹配返回空列表，不按 VID/PID 合并多台或多个功能。 |
| `UsbSharp.Discovery.UsbDeviceMatch` | 只读 `ushort VendorId`、`ushort ProductId`、`string DevicePath`，以及 `UsbDevice Open()` | 每次调用产生独立会话，打开后复核 VID/PID。路径只用于本次枚举和诊断，不能证明同型号设备在重插后仍是原实体。 |
| `UsbSharp.UsbDevice` | `UsbClaimedInterface ClaimInterface(byte interfaceNumber)` | 参数为 bInterfaceNumber。同一会话重复声明返回同一视图。设备关闭时统一释放。Linux 第一版在开始 I/O 前声明全部所需接口。 |
| `UsbSharp.UsbClaimedInterface` | 只读 `byte InterfaceNumber`，`IReadOnlyList<UsbEndpoint> QueryActiveEndpoints()` | 返回当前设置的非零端点快照。端点属于会话、接口、当前声明及设置代数。不同接口可独立工作。 |
| 同上 | `Task SetAlternateSettingAsync(byte settingNumber)` | 按 bAlternateSetting 值选择，等待目标接口旧请求收尾。设置切换没有隐式重投，也不提供无法保证生效的中途取消。 |

沿用 `UsbDevice.ReadDeviceDescriptor()`、`ReadActiveConfiguration()`、`ReadAsync(UsbEndpoint, Memory<byte>[, CancellationToken])`、`WriteAsync(UsbEndpoint, ReadOnlyMemory<byte>[, CancellationToken])` 和返回 `Task<int>` 的 `ControlReadAsync` / `ControlWriteAsync`。首批跨平台控制请求保证设备接收方、最大 4096 B。接口与端点接收方的公共路由待下一批评审，不能让关联接口请求误走初始句柄。应用使用专用设置入口切换，不把 SET_INTERFACE 编成通用控制请求。

端点公开的共同字段包括 `InterfaceNumber`、`AlternateSetting`、`PipeId`、`Number`、`IsIn`、`IsOut`、`TransferType`、`MaximumPacketSize` 和 `Interval`。以 Bulk/Interrupt 为收发范围。空读先校验端点再返回 0，空写提交真实零长度请求。短读只消费实际返回的字节，短写不自动续发。收到取消通知后仍须等原 Task 完成再复用缓冲区。调用者的 `WaitAsync` 超时只停止等待。

## 3. Windows 兼容和运行时分派

| 项目 | Windows | Linux |
|---|---|---|
| 发现单位 | 一个可打开的 WinUSB 功能 | 一个 usbfs 设备节点 |
| 接口号 | 先比较初始接口的描述符，再按 WinUSB 关联索引枚举并复用已取得的句柄。只匹配实际接口号，超出该 WinUSB 功能的接口不可见。 | 直接 `CLAIMINTERFACE`，不自动卸载占用驱动。 |
| 当前设置 | 用当前设置值匹配枚举得到的接口描述符，再以相应索引查询管道。 | 读取活动配置，多设置时核对 GET_INTERFACE，启动异步后由会话保留已确认快照。 |
| 完成 | 默认事件池，沿用 `UsbSharp.WinUsb.UseThreadPoolIo` 选择 IOCP。 | usbfs URB 拥有者线程、poll 和 eventfd。 |

保留 Windows 的 `UsbDeviceInfo(string DevicePath, Guid InterfaceClassGuid)` 构造和解构、`UsbDeviceEnumerator.Enumerate(...)`、`GetAssociatedInterface(index)` 和 `QueryEndpoints(alternateSettingIndex)`。新增视图与原 `UsbInterface` 可以共存。不能把初始接口虚构为关联索引 0，也不对 Linux 快照填假 GUID。例如本次板卡的命令接口号是 1，Windows 关联索引为 0。另见 [WinUSB 关联索引](https://learn.microsoft.com/windows/win32/api/winusb/nf-winusb-winusb_getassociatedinterface) 和 [备用设置查询索引](https://learn.microsoft.com/windows/win32/api/winusb/nf-winusb-winusb_queryinterfacesettings)。

**提议的发行结构**为一个包 ID、一个程序集名、`net11.0` 与 `net11.0-windows` 两个资产。通用资产在 Windows 和 Linux 都应能运行，按 OS 在发现或打开时选后端。Windows 资产是兼容超集，保留全部旧入口、IOCP 和专属策略。只共享描述符和公共契约，保留各平台的请求对象与完成引擎。公共管道任务直接返回后端原 Task，避免引入第二个每笔完成源。Windows 专有能力如 GUID 监听、RAW_IO，不出现在通用 API 的承诺中。首轮 Linux 验收范围是 x64/glibc。

**本次可运行原型**使用同一份消费代码和两个编译目标，分别链接现有 Linux 与 Windows 源码。它只验证调用形状及对应目标下的行为。`net11.0` 的测试适配器仅接 Linux，未实现通用资产下的 Windows 运行时分派。Linux 原型在完整数组上复用后端，切片、部分自定义内存和控制载荷使用暂存，未承诺零拷贝、切片异常进度回传或与 Windows 等价的自定义内存生命周期。正式打包前还需统一描述符类型身份、补只引用 NuGet 的外部示例和跨 TFM API 兼容检查。

## 4. 运行期间切换设置

1. 先验证声明、目标设置值、设备状态。无效值立即拒绝，不改变当前端点。一次设备会话同一时刻只允许一个切换操作。
2. 进入切换后立即撤销目标接口快照，暂停其端点和对应控制请求的接纳。排队未提交的请求直接结束，已提交的逐一 DISCARD 并等待 REAP。在争用时以实际完成为准，正常完成保留长度。
3. 确认目标接口旧任务已经结束后，由原 URB 所有者执行 SET_INTERFACE，多设置接口读回 GET_INTERFACE。其他接口请求继续保留。拥有者执行同步 ioctl 的短暂区间可能推迟其他完成交付。
4. 成功后发布全新快照，失败不复活旧引用。保留配置描述符以支持显式重试。设备关闭若先于切换提交则不再设置，已进入原生调用时等待其退出。排空阶段两秒后仍不能回收则关闭整个私有 fd 并失败收尾，其他接口也将受影响。该期限不保证内核 ioctl 自身返回时间。

**错误契约提议**：保留 Windows 现有 `UsbException` 的成员、构造函数和原始 Win32 码。正式公共层增加可区分 Win32、Linux errno 和无原生码三种来源的属性，以及归一化原因（如 Busy、Disconnected、Stall、InterfaceChanged）。原生码与可用的部分进度也要保留。调用者定向取消携原令牌，切换打断不冒充调用者取消。当前 Linux 内部使用 `UsbfsInterfaceChangedException`，原生失败通过内层 `UsbfsException` 传递；公共异常映射尚未实现。旧会话端点、方向错误、设置切换中和已关闭分别按参数或生命周期错误报告。

## 5. 本轮验收与未决项

- [逐进程输出](../benchmarks/experiments/linux-usbfs-l2/portable.jsonl)和[离线复核](../benchmarks/experiments/linux-usbfs-l2/verify_portable.py)覆盖同一份 Consumer。两个 DLL 均在 Ubuntu 22.04.5 测试机上用 SDK 11.0.100 从源码构建。Windows 运行从测试机取回并核对哈希的 Windows DLL。
- Windows S 型 `34b7:6877`（AUS 2.0.3）分别使用事件池和 IOCP，Ubuntu D 型 `34b7:6632`（AUD 2.0.1）使用 usbfs。每条路径 8 个进程，每进程 32 次切片读写应答，加 1 轮四笔读取中取消第三笔并验证另 3 个应答。共 840 个有效 GET_VERSION 应答，24 轮取消均保留原令牌。两种设备和固件不同，此处只验证行为。
- Windows S 型每次 `ReadDeviceDescriptor()` 给出的 iProduct 为 4，标准控制 GET_DESCRIPTOR 返回 2。同步、异步控制读逐字节一致。探针只对这一已记录的 S 型字段差异做了显式检查，其他字段仍须一致。Linux D 型两次读取均为 2。保留各入口的实际结果，不在库内改写。原因待定位。
- 双接口 Gadget 的 8 次 KVM 冷启动覆盖 128 次运行中切换、512 笔目标接口读取排空、128 笔其他接口读取继续完成、384 对新端点回环。每次还验证一次原生切换 STALL 后拒绝旧端点和重试恢复。未使用物理板卡做备用设置切换。Windows 当前验证了普通读写和取消，Windows 多备用设置切换仍待相应硬件。
- 无硬件回归覆盖 70 笔队列积压、成功和撤销竞争、原生设置失败、切换前与切换中关闭、断连。S 型原生 Linux 直连与 WSL 对照仍待补。

## 6. 复测

```bash
# 测试机仓库根目录。list 不打开设备，board 仅用于明确选定的 DM 板。
export PATH="$PWD/.dotnet:$PATH"
bash scripts/verify-linux-usbfs.sh
app=tests/UsbSharp.Portable.Contract/bin/Release
dotnet "$app/net11.0/UsbSharp.Portable.Contract.dll" board 6632
python3 -B benchmarks/experiments/linux-usbfs-l2/verify_portable.py
```

Windows 运行 `dotnet UsbSharp.Portable.Contract.dll board 6877`。IOCP 组通过单独的 runtimeconfig 在打开前设置 `UsbSharp.WinUsb.UseThreadPoolIo=true`。Gadget 用例按 [虚拟设备验收](Linux-usbfs-Gadget验收.md) 的脚本执行。测试工程不发布到 NuGet。
