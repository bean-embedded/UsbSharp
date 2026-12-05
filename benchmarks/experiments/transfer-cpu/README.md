# 普通异步读写与多端点会话的 CPU 差分

普通 `ReadAsync` / `WriteAsync` 比 #67 多端点会话多用 **86.98 µs CPU/笔**，六组无插桩真机配对均为正。四组独立 WPR 配对中，差值最大的是 **.NET 线程池工作线程等待新工作时的自旋**，单项为 **60.55 µs/笔**。板卡为 DM-USB2CANFD-S、AUS 2.0.3 `386297c`，主机为 Windows x64、.NET 11.0.0。代码基于 `c6964ca`。两个入口使用相同调用程序和库，每个进程从实际加载的 `UsbSharp.dll` 读取 SHA-256 `72a5524ce30f09f720ec035f4c6157c4c77306b5a2cf3059aa95c198a3211bb6`。[逐窗记录](runs.jsonl)

| 无插桩热窗口，各路径中位数 | 普通事件池 + Task.WhenAny | 多端点会话 |
|---|---:|---:|
| 全进程 CPU，µs/笔 | 109.22 | 23.21 |
| 校验吞吐，帧/s | 6,892 | 6,907 |
| 读取 P99，ms | 3.030 | 3.034 |
| 取消至排空，ms | 0.340 | 0.202 |

每个进程先预热 2 秒，再测 8 秒。两边共用组包、信用流控及逐帧校验循环，深度为四笔 4 KiB 数据 IN、一笔 512 B 状态 IN 和一笔最多七帧的 OUT，RAW_IO 关闭。每笔指热窗口实际领取的一次 USB 传输，含状态 IN。六组依次节省 81.75、87.10、63.39、86.87、101.14、87.41 µs/笔。含预热共核验 826,416 帧，每窗主机与板卡计数一致，丢失及重复均为零，恢复 CAN0 配置后已读回确认。[同一收发循环](../../UsbSharp.Benchmarks/CanLoopbackStream.cs)

## 热窗口 CPU 栈

表内单位均为 µs/笔。先用每个 PID 热窗中的采样次数乘以 ETL 记录的采样间隔，再除以该窗 `WindowTransfers`。前三行按可归属的配对差中位数排序。后三列独立取中位数，每组内部可对账，各行中位数相加可能不同于总差。[完整栈和各线程采样数](hot-stacks.zip) · [离线复算](compare.py)

| 栈类别或余额 | 普通 | 会话 | 普通 − 会话 | 四组配对差 |
|---|---:|---:|---:|---|
| 工作线程等待中的自旋 `LowLevelLifoSemaphore.Wait/WaitSlow → ThreadNative_SpinWait` | 60.55 | 0.00 | **+60.55** | +62.10、+62.04、+57.62、+59.06 |
| 同一信号量上其余等待工作，例如 `WaitAsWaiter → Block → WaitOnAddress` | 9.35 | 0.00 | **+9.33** | +10.81、+9.08、+9.58、+8.81 |
| 工作线程调度，例如 `WorkerThread.WorkerDoWork → ThreadPoolWorkQueue.Dispatch` | 2.57 | 0.00 | **+2.57** | +3.11、+2.04、+2.61、+2.54 |
| 有 CPU 样本、栈无法归入已识别类别 | 5.25 | 0.35 | +4.90 | +5.76、+4.69、+4.09、+5.10 |
| 全进程计时减全部 CPU 样本 | 13.08 | 0.43 | +13.92 | +13.43、+14.41、−0.54、+19.36 |
| 全部采样 CPU | 101.78 | 27.71 | +73.07 | +67.56、+72.71、+78.13、+73.44 |
| 全进程 CPU（诊断窗） | 118.09 | 28.13 | +84.05 | +80.99、+87.12、+77.59、+92.80 |

在同一分类中，收发循环自身的配对差为 **+1.21**，请求创建、固定和释放为 **+0.84**，能直接辨认的完成发布及续体调度为 **+0.47**，调用方 `WhenAny` 为 **+0.33**。会话端点等待一项为 **−5.16**，即会话在这里用的 CPU 更多。直接栈归属无法把异步唤醒后的自旋反推给某个提交点。采样只覆盖正在 CPU 上执行的时刻，即使栈名包含 `Wait`，数值也不包含线程睡眠的墙钟时间。[分类规则](report.cs)

WPR 使用管理员权限采集四组独立进程对。按 PID 及 `UsbSharp-Benchmark` 的第二对起止标记筛选，排除 ISR/DPC。八个热窗共 239,306 笔 USB 完成，15,953 个 CPU 样本，每个都有调用栈，采样间隔 1 ms、丢事件数为零。普通路径每窗覆盖 7～8 个被采中的线程，会话每窗 3～4 个。原生系统及 CLR 符号来自 Microsoft 符号服务器，托管方法名来自 CLR 事件，未解析帧用 `!?` 保留。分类互斥，先识别同时具有自旋叶帧及信号量调用者的栈，其余从叶帧向外找，通用工作线程调度在最后匹配。诊断期间有过离线解析与采集重叠，绝对性能取独立的无插桩六组。[WPR 配置](windows.wprp)

早期采集出现 ETW 丢事件。缩小 CLR 提供程序范围并增加缓冲区后，整组补录受影响的第 1、2 组。最终采集先后为第 3、4、1、2 组，两个启动位置各占一半。归档含每个有效热窗的 PID、传输数、进程 CPU、所有线程计数、按完整符号栈聚合的样本及 ETL 哈希。逐组先计算进程 CPU 与采样 CPU 的余额，保留其符号。不同计数器及有限采样都会影响余额。[原始无插桩数据](runs.jsonl) · [热窗归档](hot-stacks.zip)

## 建议的下一批改动

先在基准启动配置里增加一个仅对测试子进程生效的 A/B 选项，让同一普通读写入口分别使用默认线程池自旋和 `System.Threading.ThreadPool.UnfairSemaphoreSpinLimit=0`。保留 `Task.WhenAny`、四笔数据 IN 和原 DLL，复测全进程 CPU、吞吐、P99、排空及 `ThreadNative_SpinWait` 的栈差。这样可以量出减少自旋实际收回多少 CPU，以及是否付出唤醒延迟。若对照成立，库内下一项候选是把一批已完成请求集中发布，测每万笔传输触发的工作线程唤醒及自旋 CPU。全局线程池策略由宿主决定。[运行时信号量实现](https://github.com/dotnet/runtime/blob/main/src/libraries/System.Private.CoreLib/src/System/Threading/LowLevelLifoSemaphore.cs)

#69 六组记录按 `事件池 CPU − 同组 LibUsbDotNet CPU / 1.5` 复算，目标差距为 **41.22 µs/笔**。集中等待单项收益为 **0.35 µs/笔**。本次两条 UsbSharp 路径的总差包含多项机制，单项可收回的 CPU 仍需通过上述干预测量。1.5 倍目标仍以同轮 LibUsbDotNet 对照验收。[#69 原始记录](../native-completion-wait/runs.jsonl)

## 复测与复算

在仓库根目录运行。诊断采集需要管理员 PowerShell、Windows Performance Recorder 及同一块空闲板卡。每轮使用新的输出路径。离线复算已归档的结果只需 Python 3。

```powershell
$study = 'benchmarks/experiments/transfer-cpu'
python -B "$study/study.py" "$study/runs.jsonl"
python -B "$study/compare.py"

dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
python "$study/study.py" artifacts/new-main.jsonl --collect
python "$study/study.py" artifacts/new-diag.jsonl --collect --wpr-dir artifacts/new-etls
$env:_NT_SYMBOL_PATH = "srv*$($env:TEMP)\UsbSharpSymbols*https://msdl.microsoft.com/download/symbols"
Get-ChildItem artifacts/new-etls/*.etl | ForEach-Object {
    dotnet run --file "$study/report.cs" -- $_.FullName artifacts/new-diag.jsonl "artifacts/$($_.BaseName).json.gz" > "artifacts/$($_.BaseName).json"
    if ($LASTEXITCODE) { throw "调用栈解析失败 $($_.Name)" }
}
```

[槽位凭据的跨线程交付成本](receipt-delivery/README.md)提供了直接消费和槽位凭据的逐线程调用栈与同窗 CPU 对账。
