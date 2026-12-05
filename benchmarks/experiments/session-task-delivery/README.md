# 固定槽多端点会话的 Task 交付成本

在 USB2CANFD-S 的零自旋回环负载下，固定槽会话经 `Task<int>` 交付比直接消费每笔多用 **32.12 µs 全进程 CPU**。四组结果为 +30.74、+34.39、+28.31、+33.51 µs/笔。普通公开读写比 Task 适配器在四组中有三组更省 CPU。下一轮优化应优先考察从原生完成到调用方消费之间的交付成本。[逐窗记录](runs.jsonl)

| 路径 | CPU（µs/笔） | 校验吞吐（帧/s） | 读取 P99（ms） | 取消至排空（ms） |
|---|---:|---:|---:|---:|
| A　#67 会话直接消费 | 23.42 | 6,928 | 3.022 | 0.260 |
| B　#67 会话经 Task 交付 | 56.34 | 6,911 | 3.022 | 0.290 |
| C　公开 `ReadAsync` / `WriteAsync` | 48.58 | 6,903 | 3.025 | 0.326 |
| D　LibUsbDotNet / libusb | 49.02 | 6,895 | 3.031 | 4,002.660 |

上表每格是四个热窗口的中位数。下表先按组内全进程 CPU 时间及实际完成的 USB 传输数计算差值或比值，再取中位数。

| 配对指标 | 第 1 组 | 第 2 组 | 第 3 组 | 第 4 组 | 中位数 |
|---|---:|---:|---:|---:|---:|
| B − A（µs/笔） | +30.74 | +34.39 | +28.31 | +33.51 | **+32.12** |
| C − B（µs/笔） | −20.67 | −8.22 | +1.09 | −4.27 | **−6.25** |
| D ÷ C（CPU 效率比） | 0.933 | 1.034 | 0.987 | 0.974 | **0.980** |

B 和 A 使用同一套会话、端点配置、固定缓冲区及原生等待方法。B 的所有者线程按提交顺序取出请求，在原生终态后通过带异步续体的 `TaskCompletionSource<int>` 发布结果。调用方用和 C、D 相同的 `Task.WhenAny` 循环，在完成校验或处理状态后显式归还对应槽。B − A 包含入队与唤醒、所有者扫描、跨线程 Task 发布、协调循环及槽的归还。单项贡献还需进一步对照。D 的适配器在数据 IN 超时后检查取消，因此这套负载的排空时间约为 4 秒。[Task 适配器](../../UsbSharp.Benchmarks/TaskSessionAdapter.cs) · [收发循环](../../UsbSharp.Benchmarks/CanLoopbackStream.cs) · [LibUsbDotNet 适配器](../../UsbSharp.LibUsbDotNetComparison/Program.cs)

## 负载与校验

本轮基于 `c5016f2`。每个独立进程都验证了 .NET 11.0.0 工作线程信号量的实际自旋次数为 0，加载的 `UsbSharp.dll` SHA-256 为 `07bf515b560131ebbf0273449650fac05c463f00a56877e4f0200c6ca3e1927c`。四条路径均使用四笔 4 KiB 数据 IN、一笔状态 IN、一笔最多七帧的 OUT。固件为 `AUS 2.0.3 (386297c)`。四组按 ABDC、BCAD、CDBA、DACB 交错，每条路径在各启动位置各出现一次。每次先预热 2 秒，再测 8 秒。

十六个热窗共完成 **479,256 笔 USB 传输**，含预热共核验 **1,104,487 帧**。每窗的序号、载荷及主机与板卡计数均通过校验，CAN0 原配置已读回恢复。读取 P99 从投递计至按序领取，取消排空从通知取消计至所有已接纳请求收尾。回归还验证了任务完成后、消费者归还前不能重投，旧任务不能归还新一轮缓冲区，原生取消被接受后必须等到驱动终态才能发布任务取消。[回归用例](../../../tests/UsbSharp.Tests/MultiEndpointTests.cs)

## 复算与上板复测

在仓库根目录执行。离线复算只需 Python 3。重新采集需要 .NET 11 x64、空闲板卡和原生 `artifacts/libusb-c/libusb-1.0.dll`。

```powershell
$study = 'benchmarks/experiments/session-task-delivery'
python -B "$study/compare.py" "$study/runs.jsonl"
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
python -B "$study/compare.py" artifacts/new-session-task.jsonl --collect
```

后续在相同四路顺序下复测了 [#76 槽位凭据和公开读写相对 LibUsbDotNet 的 CPU 效率](slot-receipt/README.md)。
