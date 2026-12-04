# 合并版本的深度四异步读取

在 DM-USB2CANFD-S（AUS 2.0.3，固件 `386297c`）上用正式 `ReadAsync` 和 `WriteAsync` 做外部回环。三个构建都包含 #56 的多槽协调循环和 #58 的基准代码。对照从 `4ecc847` 只撤回 `e744986`，还原每个请求独立持有完成源的实现。第三个构建加入查询异常和取消原因修复。实验使用 .NET 11 Release x64，RAW_IO 关闭，数据 IN 深度 4，每笔 4096 B，14 帧发送窗口，每个 OUT 最多 7 帧。

| 构建 | 托管 B/笔 | 帧/s | CPU ms/4s | 读取 P99 ms | 首次排空 ms | 热态排空 ms |
|---|---:|---:|---:|---:|---:|---:|
| 仅撤回 #57 的对照 | 609.6 | 6,889 | 1,578 | 3.056 | 5.864 | 0.456 |
| 合并提交 `4ecc847` | 584.7 | 6,859 | 1,805 | 3.146 | 6.130 | 0.508 |
| 异常修复 `adc160b` | 583.8 | 6,800 | 2,094 | 4.613 | 8.992 | 0.765 |

六组遍历三个构建的全部运行顺序。每个进程连续重开设备两次，各测四秒。表中分配、CPU、帧率和 RX P99 取每个进程第二轮的中位数。B/笔先按本轮 `ProcessAllocatedBytes / WindowTransfers` 计算，含状态 IN、数据 IN、数据 OUT 和协调循环。合并版本在 6/6 组中分配较低，两个中位数相差 24.9 B/笔（4.1%）。本批修复构建的 CPU 和 RX P99 中位数较高。各构建冷、热排空分别有六个观测。36 轮共验证 980,127 帧，各轮主机与固件计数一致，CAN0 原配置与使能状态均已恢复。[逐轮计数、时延和构建哈希](runs.jsonl)

## 查询故障与关闭

在真实 WinUSB 会话上挂四笔空闲数据 IN，定向取消第三笔。其第一次托管结果查询主动抛出 `IOException`，后续重查调用真实 WinUSB。观察到注入后关闭整个会话，核对第三笔保留同一异常对象，其余三笔均以取消结束，最后读回固件版本。注册等待与批量等待各完成 64 次重开，测试全程由系统发送 I/O 事件。每八轮关闭后取一次资源样本。[128 轮故障注入的资源取样](query-fault.jsonl)

无硬件回归另覆盖立即完成路径、重查再次抛出和 `ERROR_IO_INCOMPLETE`。原生结果暂不可确认期间，其他三笔可排空，目标缓冲区仍由槽持有，关闭任务仍在等待。放行目标终态后只释放一次，向调用方发布首次异常。

## 复测

分别以 `4ecc847`、该提交执行 `git revert --no-commit e744986` 的独立检出、以及 `adc160b` 构建 `benchmarks/UsbSharp.LibUsbDotNetComparison`。清除 `USBSHARP_READ_SESSION` 和 `USBSHARP_FRAME_LATENCY`，每组用各自的程序集执行 `dotnet <比较程序.dll> usbsharp 4 2 --read-depth 4`。在本 PR 的测试构建中执行以下两条命令复测实机故障，开始前应使数据端点空闲。

```powershell
dotnet <UsbSharp.Tests.dll> --usb2canfd-read-session registered 64 query-fault
dotnet <UsbSharp.Tests.dll> --usb2canfd-read-session batch 64 query-fault
```
