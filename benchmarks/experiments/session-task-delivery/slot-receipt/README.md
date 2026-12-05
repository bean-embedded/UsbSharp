# 零自旋下四条 USB 收发路径的 CPU 效率

槽位凭据和普通公开读写在四组中均未达到同组 LibUsbDotNet 的 1.5 倍 CPU 效率。效率比按各组 `LibUsbDotNet CPU / UsbSharp CPU` 计算，槽位凭据的中位数为 **0.886 倍**，公开读写为 **0.983 倍**。要达到 1.5 倍，各自还需节省 **27.40** 和 **21.39 µs/笔**（先逐组计算，再取中位数）。

| 四个热窗口的中位数 | CPU（µs/笔） | 托管分配（B/笔） | 校验吞吐（帧/s） | 读取 P99（ms） | 取消排空（ms） |
|---|---:|---:|---:|---:|---:|
| A　#67 会话直接消费 | 26.91 | 0.016 | 6,916 | 3.042 | 0.389 |
| B　#76 槽位凭据 | 60.08 | 0.019 | 6,902 | 3.117 | 0.467 |
| C　普通公开读写 | 61.31 | 585.82 | 6,883 | 3.046 | 0.418 |
| D　LibUsbDotNet | 59.58 | 739.98 | 6,875 | 3.047 | 4,011.505 |

| 同组配对指标 | ABDC | BCAD | CDBA | DACB | 中位数 |
|---|---:|---:|---:|---:|---:|
| B − A（µs/笔） | +30.61 | +37.06 | +33.08 | +35.72 | **+34.40** |
| D ÷ B（倍） | 0.665 | 0.904 | 1.177 | 0.868 | **0.886** |
| D ÷ C（倍） | 0.601 | 1.093 | 0.962 | 1.004 | **0.983** |
| B − D/1.5（距目标的 µs/笔） | 31.93 | 28.38 | 12.17 | 26.43 | **27.40** |
| C − D/1.5（距目标的 µs/笔） | 38.02 | 16.05 | 24.80 | 17.98 | **21.39** |

槽位凭据热态分配约 0.02 B/笔，跨线程路径在四组中仍比直接消费多用 30.61～37.06 µs/笔。这段差值包含提交入队、所有者唤醒与扫描、消费者恢复、结果领取及缓冲区归还。下一次会话优化建议在独立诊断窗口分别采集所有者与消费者的 CPU 栈，先定位这 34.40 µs/笔中的主要开销。普通公开读写有自己的完成路径，应继续以 C 对 D 验收。

16 个热窗共完成 **478,130** 笔 USB 传输，吞吐范围为 6,853～6,932 帧/s。含预热的 32 个窗口共校验 **1,099,951** 帧，所有窗口的主机与板卡计数、配置恢复读回均通过。

## 测量方法

本轮使用合入 #76 的 `4ab8d54` 进行一次 Release 构建。四路共用比较程序、库和零自旋运行时配置，采集脚本在首尾核对程序集、依赖清单及原生 libusb 的 SHA-256。每个子进程另行读回实际自旋数和加载的 `UsbSharp.dll` 哈希。A 直接消费 #67 多端点会话。B 使用 #76 固定槽位凭据和每轮注册一次取消回调的扫描通知。C 调用公开 `ReadAsync` / `WriteAsync`。D 调用 LibUsbDotNet 3.0.224，使用 libusb 1.0.30。C、D 均以 `Task.WhenAny` 协调收发。[公开读写调用方](../../../UsbSharp.Benchmarks/CanLoopback.cs) · [四路入口](../../../UsbSharp.LibUsbDotNetComparison/Program.cs)

沿用 #73 的 ABDC、BCAD、CDBA、DACB 顺序，每条路径在四个启动位置各出现一次。每个独立进程预热 2 秒，随后测量 8 秒。DM-USB2CANFD-S 使用 CAN0 外部回环，四笔 4 KiB 数据 IN、一笔状态 IN 和一笔最多七帧的 OUT，RAW_IO 关闭。每窗核验帧序号和载荷、主机与板卡计数、流控及配置恢复读回。[#73 测量口径](../README.md) · [逐窗 JSONL 与构建哈希](runs.jsonl)

全进程 CPU 微秒数除以该热窗实际完成的数据 IN、状态 IN 与 OUT 传输总数。吞吐以校验通过的 CAN 帧计。P99 从数据 IN 投递计至按序消费，包含排队。排空从发起取消计至已接纳请求结束。LibUsbDotNet 适配器在数据 IN 的原生读取返回或超时后检查取消，所以本配置的排空受读超时影响。[收发循环](../../../UsbSharp.Benchmarks/CanLoopbackStream.cs) · [LibUsbDotNet 适配器](../../../UsbSharp.LibUsbDotNetComparison/Program.cs)

在仓库根目录运行以下命令可离线复算，或采集到一个新文件。

```powershell
$study = 'benchmarks/experiments/session-task-delivery'
python -B "$study/compare.py" "$study/slot-receipt/runs.jsonl" --slot-receipt
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
python -B "$study/compare.py" artifacts/new-four-way-receipt.jsonl --slot-receipt --collect
```
