# UsbSharp 阶段 10 公开 API 规范

**规范版本 1.0，2026-12-04 批准。** 目标框架为 `net11.0-windows`，现有公开 API 以 `5f2fddc` 为基线。`0.1.0-preview.3` 已实现本文规定的持续读取契约并通过仓库外包消费验收。当前包可直接调用的入口见[公开 API 使用说明](公开API.md)。

## 1. 应用从哪里进入

| 场景 | 推荐入口 | 所有权与边界 |
| --- | --- | --- |
| 发现设备 | `UsbDeviceEnumerator.Enumerate(Guid)`，当前检出也提供 `Enumerate(ushort vendorId, ushort productId)` | 枚举返回接口快照。多个同型号设备或复合功能可能同时匹配，由应用选择路径。VID/PID 重载查通用 WinUSB 接口类，厂商自定义接口类可按 GUID 枚举。 |
| 打开和选端点 | `UsbDeviceInfo.Open()`、`UsbDevice.QueryEndpoints()`、`UsbInterface.QueryEndpoints()` | 打开方释放 `UsbDevice`。端点属于特定会话、接口及备用设置代数。重开或切换设置后重新查询。 |
| 单笔读写 | `Read` / `Write` 返回 `int`，`ReadAsync` / `WriteAsync` 返回 `Task<int>` | 应用提供缓冲区，按实际字节数处理。缓冲区可在原始任务结束后复用。令牌请求取消这一笔原生传输。 |
| 控制、恢复、热插拔 | `ControlTransfer`、描述符方法、管道策略、`AbortPipeAsync` / `RecoverPipeAsync`、`UsbDeviceWatcher.WatchAsync` | 应用决定重试和协议恢复。若通过 `UsbDeviceConnection.ApplyAsync` 取得设备，由 connection 管理其关闭。 |
| 持续读取一个 IN 端点 | `UsbDevice.OpenReadSession` → `UsbReadSession.ReadAsync` → `UsbReadBlock.Dispose` | 设备拥有原生句柄，读取会话拥有请求槽，消费者按块借用已完成的数据。帧协议与跨块组包由应用处理。 |

阶段 10 以现有单笔 API 作为兼容基线，新增入口采用加法扩展。包预览期间记录公开签名和行为的变化。发现、传输及异常的现行约定见[公开 API](公开API.md)。

### 1.1 单笔传输参考（本地预览包已提供）

下列成员均位于 `UsbSharp.UsbDevice`。异步读写各有两个重载，省略令牌时等同于传入 `CancellationToken.None`。

```csharp
public int Read(UsbEndpoint endpoint, Span<byte> buffer);
public int Write(UsbEndpoint endpoint, ReadOnlySpan<byte> buffer);
public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer);
public Task<int> ReadAsync(UsbEndpoint endpoint, Memory<byte> buffer, CancellationToken cancellationToken);
public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer);
public Task<int> WriteAsync(UsbEndpoint endpoint, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);
public int ControlTransfer(byte requestType, byte request, ushort value, ushort index, Span<byte> buffer);
public int ReadDescriptor(byte descriptorType, byte descriptorIndex, ushort languageId, Span<byte> buffer);
public byte[] ReadConfigurationDescriptor(byte descriptorIndex = 0);
```

调用方用 `buffer[..count]` 消费一次成功读取。短写返回实际写入的字节数，是否补发由设备协议决定。同步方法借用缓冲区到返回，异步方法借用到原始传输任务结束。`transfer.WaitAsync(timeout)` 到期时，调用方仍需保留缓冲区，等原始 `transfer` 结束后再复用。驱动报告传输失败时，可从 `UsbException` 读取 `Operation`、`NativeErrorCode` 和 `PipeId`。

## 2. 持续读取的公开签名与用法

以下签名位于 `UsbSharp` 命名空间。会话由设备创建，有效数据块由会话交付。代码块列出公开成员签名。

```csharp
// UsbDevice 新成员
public UsbReadSession OpenReadSession(UsbEndpoint endpoint, int blockSize, int depth);

// public sealed class UsbReadSession : IAsyncDisposable
public ValueTask<UsbReadBlock> ReadAsync(CancellationToken cancellationToken = default);
public ValueTask DisposeAsync();

// public readonly struct UsbReadBlock : IDisposable
public ReadOnlyMemory<byte> Data { get; }
public void Dispose();
```

调用方已经选定设备和 IN 端点时，可将收到的字节写给异步消费者。`block` 的 `using` 范围覆盖整次 `WriteAsync`，包括它挂起的时间。

```csharp
static async Task CopyInputAsync(UsbDevice device, UsbEndpoint input,
    Stream destination, CancellationToken stop)
{
    await using var reader = device.OpenReadSession(input, blockSize: 4096, depth: 4);
    while (true)
    {
        using var block = await reader.ReadAsync(stop);
        await destination.WriteAsync(block.Data, stop);
    }
}
```

由循环外的调用方处理正常取消。成功短读交付实际长度，成功零字节读取交付空块，循环可以继续。块归还前可以跨 `await` 使用。需要在归还后保存内容的消费者，在归还前复制所需字节。

## 3. 领取、顺序与内存预算

- **何时开始。** `OpenReadSession` 同步校验参数、取得端点独占权并建立槽。打开失败时回滚已取得的资源。第一次有效 `ReadAsync` 才开始最多 `depth` 笔预读。已经取消的首次领取返回带原令牌的取消结果，原生提交数为零。预读启动到一半发生故障时，保留触发故障并排空已接纳的请求。
- **容量。** 调用方必须显式传入 `blockSize` 和 `depth`。有效范围为 `blockSize > 0`、`1 ≤ depth ≤ 4`、`(long)blockSize * depth ≤ 67_108_864` 字节（64 MiB，含边界）。超出库的容量边界抛 `ArgumentOutOfRangeException`。沿用设备对端点类型、方向及 RAW_IO 块长的校验。64 MiB 计入该会话所有槽的数据缓冲区容量。设备策略可施加更小限制。验收覆盖全部四个深度。
- **顺序。** 每次原生提交取得单调序号，按序号交付成功块。假设 A、B、C、D 已依次提交，B 先完成时等 A。消费者先归还 B、后归还 A 时，新提交依次排到 D 之后。槽索引和归还顺序都不能推导原始字节流顺序。
- **背压。** 在途、已完成待领、已借出三类块合计最多 `depth`。消费者可以持有多块，每次只允许一个尚未结束的领取。并发第二次领取抛 `InvalidOperationException`。若全部块都被消费者持有，下一次领取等待归还，期间原生提交计数保持稳定。
- **块的表示。** `UsbReadBlock` 为 `readonly struct`，关联一个槽和本次借用代数。所有副本共享一次归还，`Dispose()` 幂等。旧副本晚到的归还直接返回。已归还或 `default` 块访问 `Data` 抛 `ObjectDisposedException`，`default.Dispose()` 安全。已取出的 `ReadOnlyMemory<byte>` 由调用方遵守同一有效期，最后一次访问必须先于归还。每次取得的 `ValueTask` 直接 `await` 一次。

## 4. 取消、故障和关闭

| 情形 | 对调用方的承诺 |
| --- | --- |
| 等待领取时取消 | 本次等待以原始令牌取消。预读继续，下一次领取仍可取得队首。取消与交付竞争时只结算一次。交付成功则调用方负责归还，取消生效则队首留给下次领取。 |
| 任意槽传输失败、断连或驱动超时 | 首个被会话观察到的故障停止重投，唤醒协调流程，取消并排空其余原生读取。排空后，挂起和后续领取都报告该故障。原生错误保留 `UsbException` 的操作名、错误码、端点。已交付块继续按各自借用期使用，尚未交付的成功块随故障收尾。 |
| 查询完成状态时抛异常 | 保留首次查询异常并主动重查。确认原生终态后再释放请求。后续事件缺席也要能完成收尾。 |
| 调用 `reader.DisposeAsync()` | 立即停止接纳与重投，取消并排空已接纳 I/O，最后释放端点独占权。正常关闭唤醒挂起领取并使其收到 `ObjectDisposedException`。故障先于关闭时向领取方保留原始故障。正常关闭后的新领取收到 `ObjectDisposedException`。并发或重复关闭观察同一收尾结果，关闭动作自身的失败由 `DisposeAsync` 报告。 |
| 持有块时关闭 reader 或父设备 | 所有已接纳 I/O 到达原生终态并完成相应清理后，关闭可以返回。已领块的 `Data` 直到归还仍有效。此时归还只释放这块存储。父设备先封住所有子会话的接纳，再排空并释放 WinUSB 句柄。 |

消费者可以在收到一块数据后执行 `await reader.DisposeAsync()`，继续读取这块，再 `Dispose()` 归还。实现如果要求先归还所有借出块才能结束关闭，这个合法调用序列就会死锁。原生请求终态和已借出数据的生命周期须分别计数。块的 `Dispose()` 负责归还并唤醒提交方。补投失败由会话进入故障收尾，保留消费者自身的异常。

### 4.1 调用方可观察的异常

| 调用 | 条件 | 结果 |
| --- | --- | --- |
| `OpenReadSession` | 空端点、其他设备的端点、OUT 端点 | 空端点抛 `ArgumentNullException`。所属设备或方向错误抛 `ArgumentException`。 |
| `OpenReadSession` | 端点传输类型为 Control 或 Isochronous | `NotSupportedException`。首版支持 Bulk / Interrupt IN。 |
| `OpenReadSession` | 容量超出第 3 节范围，或设备已关闭 | 容量错误抛 `ArgumentOutOfRangeException`。已关闭的设备抛 `ObjectDisposedException`。 |
| `OpenReadSession` | 备用设置快照失效，或同一端点正被普通读取或其他读取会话占用 | `InvalidOperationException`。设置变化后应重新查询端点。 |
| `reader.ReadAsync(token)` | 同时发起第二个领取，或本次等待被令牌取消 | 并发领取抛 `InvalidOperationException`。令牌取消获胜时收到携带该令牌的 `OperationCanceledException`。 |
| `block.Data` | 块为 `default`，或任一副本已归还该块 | `ObjectDisposedException`。对此块再次调用 `Dispose()` 安全。 |

异步调用的 `try` 范围应覆盖方法调用和 `await`，使参数错误、取消及传输错误都能在同一作用域处理。

## 5. 与现有端点操作如何配合

独占范围是同一 `UsbDevice`、同一接口、同一管道。打开读取会话与普通读的接纳必须在同一设备生命周期锁内判定。有已接纳的普通读取或已有 reader 时，打开会话抛 `InvalidOperationException`。reader 存活时，在同一管道发起普通 `Read` / `ReadAsync` 或打开第二个 reader，均抛 `InvalidOperationException`。其他管道按现有规则并行收发。

同一管道的策略写入、`AbortPipeAsync`、`RecoverPipeAsync`，以及所属接口的备用设置切换，在 reader 独占期间均返回冲突错误 `InvalidOperationException`。标准 `SET_INTERFACE` 控制请求也遵守这条规则。应用按 **关闭读取会话 → 维护管道或切换设置 → 按需重新查询端点 → 打开新会话** 的顺序恢复。父设备关闭、热拔插可以从任一状态触发排空。会话关闭必须在设备锁外等待，块的迟到归还不得重新访问已关闭的设备。

## 6. 验收和交付

1. **外部调用验证。** 扩展已有本地包消费脚本。独立消费项目通过 `PackageReference` 编译单笔读取及第 2 节的持续读取示例，核对公开签名、XML 注释和异常说明。已有本地包验证见[消费脚本](../scripts/verify-package.ps1)。
2. **资源与竞态。** x64、x86 验证反序完成及反序归还、全持块时背压、取消领取后无丢块、复制块重复归还、并发领取冲突、持块关闭父设备、非队首失败、无后续事件时主动排空，以及普通读与会话打开竞争。每笔已提交请求最多释放一次。保留原始异常及令牌。
3. **性能。** 同一块板、同一公开消费循环，在深度 1、4 比较正式单笔 API 和新会话。将每块领取、消费和归还都放入测量窗口，记录 B/笔、CPU/万笔、吞吐、读取 P99 和冷/热排空。等待方式作为内部决策。已有存储控制实验深度 4 为 536.9 → 517.3 B/笔，每组仅两个热样本。公开接口的收益以外部消费者实测为准。[存储控制实验](../benchmarks/experiments/continuous-read/README.md) · [正式路径基线](../benchmarks/experiments/public-read-profile/README.md)
4. **版本收尾。** 先完成 API 签名快照、包消费和变更记录，再形成下一本地预览包。支持矩阵单列 Windows x64 / x86 回归与实际板卡覆盖。四笔读取中物理拔插按阶段 09 清单记录。稳定版前核对许可证、包元数据、文档和上一版回退路径。[项目进度](开发进度.md)

## 7. 首版验收用例

| 场景 | 可观察结果 |
| --- | --- |
| 以已取消令牌首次领取，再用有效令牌领取 | 首次返回原始取消令牌，原生提交数为 0。第二次成功启动预读。 |
| 队首完成与取消领取同时发生 | 同一序号最多交付一次。取消胜出时，下次领取仍得到该队首。 |
| 深度 4 的完成和归还顺序不同 | 成功块按原生提交序号交付。持有四块时第五次领取等待，归还一块后最多补投一笔。 |
| 块复制后重复归还，原槽已被新一代使用 | 旧副本访问 `Data` 抛 `ObjectDisposedException`，其 `Dispose()` 保持幂等，新一代数据及提交计数保持正确。 |
| 持块关闭会话或父设备 | 原生请求排空后关闭完成。原块仍可读取，归还后释放其存储。 |
| 非队首原生失败或终态查询抛异常 | 停止整组重投并排空，向领取方保留首次故障。查询异常后主动重查，即使没有新的完成通知，也能在原生终态到达后退出。 |
| 普通读取与打开会话并发争用同一管道 | 只接纳一方，对方观察到 `InvalidOperationException`，其他管道可正常传输。 |
| 深度和容量边界 | 覆盖深度 1、2、3、4，拒绝 0、5 及非正块长。在设备能力允许时接受总容量恰好 64 MiB，拒绝超额值及可能使 32 位乘积回绕的参数。 |
