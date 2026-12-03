# 同一 Bulk IN 端点的并发读取

在 DM-USB2CANFD-S（AUS 2.0.3，固件 `386297c`）上，将 `0x81` 数据端点的同时在途读取数从 1 调到 4，对照正式 `ReadAsync` 路径、单线程 WinUSB 实验原型和原生 C/libusb 1.0.30。每笔读取有独立的 4096 B 缓冲区。按提交顺序交付实际读到的字节，原缓冲区消费完毕后才重新提交，跨 USB 包的 CAN 记录可以沿用同一个解析器。状态 IN 和数据 OUT 各保留一个槽。单线程原型只等待当前可消费的队首、状态 IN、数据 OUT 或取消信号。[实验补丁](depth.patch) · [原始单线程原型](../winusb-wait-set/README.md)

## 真机结果

| 实现 | IN 深度 | 进程 CPU（ms） | 吞吐（帧/s） | RX P99（ms） | 热态排空（ms） | 托管分配（B/笔） |
|---|---:|---:|---:|---:|---:|---:|
| 普通 `ReadAsync` | 1 | 2367.2 | 6,878 | 0.810 | 0.306 | 584.541 |
| 普通 `ReadAsync` | 4 | 2171.9 | 6,892 | 3.032 | 0.311 | 586.788 |
| 单线程 WinUSB 原型 | 1 | 562.5 | 6,912 | 0.803 | 0.436 | 0.026 |
| 单线程 WinUSB 原型 | 4 | 476.6 | 6,898 | 3.037 | 0.274 | 0.026 |
| C/libusb | 1 | 531.2 | 6,884 | 0.798 | 0.112 | 不适用 |
| C/libusb | 4 | 304.7 | 6,897 | 3.031 | 0.129 | 不适用 |

在这块板的 14 帧发送窗口下，三种实现从深度 1 增至 4 的吞吐中位数变化都小于 1%，单笔读的 P99 则从约 0.8 ms 增至约 3 ms。深度 4 时，单线程原型的 CPU 中位数比普通 `ReadAsync` 低 78.1%，比 C/libusb 高 56.4%。低分配的效果在四笔并发中得以保留。单板结果尚不足以为其他设备选定默认读取深度。

共测 6 组。每组轮换三种实现，每种实现都测两个深度，后三组颠倒前面各组的深度顺序。每个组合启动一个独立进程，先完整运行 2 秒并排空、恢复配置，再测量 5 秒。表中列出 6 个正式窗口的中位数。36 个正式窗口共校验 1,241,035 帧，加上 36 次预热共 1,733,837 帧。每轮主机确认的发送数、验证的接收数和固件的接纳、发送完成、接收计数均相等，重复、缺失、板卡丢弃和发送错误均为零。每轮都读回了 CAN0 的原位定时和模式，并恢复原使能状态。[原始数据，第 1～3 组](runs.jsonl) · [原始数据，第 4～6 组](reverse.jsonl)

## 测量口径

- Windows x64、.NET 11.0.0、RAW_IO 关闭。CAN 外部回环使用 64 B CAN FD 帧，数据段 5 Mbit/s，发送窗口固定为 14 帧，每笔 USB OUT 最多组 7 帧。USB 请求深度只改变数据 IN。
- 每笔托管分配先按本轮 `ProcessAllocatedBytes / WindowTransfers` 计算，再对各轮取中位数。分母包括数据 IN、状态 IN 和数据 OUT。分配包含协调循环和计时，不包含预先分配的缓冲区。C/libusb 没有 CLR 托管堆。CPU 列是 5 秒窗口内整个进程消耗的 CPU 时间。
- RX P99 为单笔非空 USB 读取从**提交到程序按序取结果**的时间，每轮最多 4096 个样本。深度 4 的请求可能在前三笔仍等待数据时就已提交，P99 因而包含排队时间。要评估单帧在总线上发出到应用收到的时间，需要另设时间点。
- 热态排空从发起取消计到所有在途请求结果收集完毕。尾帧、板卡统计和配置恢复另行执行。每个正式窗口之前都已在同一进程走过一次完整取消。C 在同一个已声明接口的设备句柄上开始第二轮，C# 每轮重开会话。每轮只产生一个排空样本。

CI 的两项独立回归使用真实 Windows 命名管道。在同一端点的四笔挂起读取中，定向取消第二笔后，其余三笔仍按提交顺序收到各自的一个字节。另一个测试在关闭期间暂停一笔结果查询，检查该缓冲区仍被固定、设备仍打开，放行后再检查四个结果和各自的解除固定次数。两项均在 x64 和 x86 Release 下通过。[回归测试](../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs)

## 复测

准备 Windows x64、.NET 11、Python 3、MinGW-w64、官方 libusb 1.0.30 x64 发行包以及这块板。在仓库根目录依次执行。两份补丁应用于 `9fb37c1` 的独立实验目录，复用原测量的单线程实现和异步入口。输出文件使用新文件名，保留已有数据。

```powershell
$study = (Resolve-Path benchmarks/experiments/bulk-in-depth).Path
$basePatch = (Resolve-Path benchmarks/experiments/winusb-wait-set/prototype.patch).Path
$libusb = (Resolve-Path artifacts/libusb-1.0.30).Path
$experiment = Join-Path (Get-Location) 'artifacts/replay-bulk-in-depth'
git worktree add --detach $experiment 9fb37c1
git -C $experiment apply $basePatch
git -C $experiment apply "$study/depth.patch"
dotnet build "$experiment/benchmarks/UsbSharp.LibUsbDotNetComparison" -c Release -warnaserror
& "$experiment/benchmarks/libusb-c/build.ps1" -LibUsbRoot $libusb
python "$study/measure.py" $experiment "$experiment/runs.jsonl"
python "$study/measure.py" $experiment "$experiment/reverse.jsonl" --reverse
```
