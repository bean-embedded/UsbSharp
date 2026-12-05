# 直接消费与槽位凭据的 WPR CPU 对照

四组 WPR 热窗口内，槽位凭据比直接消费每笔多用 **33.45 µs 全进程 CPU**（配对均值），配对中位数为 **32.64 µs/笔**。四个指定环节在可辨认的栈上合计多用 **5.91 µs/笔**，其中所有者出队和扫描占 **3.12**。另有 **8.14 µs/笔** 在线程池调度与信号量栈上，**13.30 µs/笔** 留在采样与全进程 CPU 的对账差额中。

| 按额外 CPU 排序（单位均为 µs/笔） | A 直接消费 | B 槽位凭据 | B − A |
|---|---:|---:|---:|
| 全进程 CPU 与采样的对账差额 | −1.93 | 11.37 | **+13.30** |
| 线程池调度和信号量，具体请求未归属 | 0.00 | 8.14 | **+8.14** |
| **所有者出队、锁与就绪扫描** | 1.47 | 4.59 | **+3.12** |
| 原生提交、端点校验与结果查询 | 14.61 | 16.81 | +2.20 |
| 所有者等待多个原生事件 | 3.54 | 5.39 | +1.85 |
| **扫描通知与可辨认的消费者等待、恢复** | 0.00 | 1.72 | **+1.72** |
| 其他已采样但未归属的栈 | 0.08 | 1.12 | +1.04 |
| **提交入队及 `_wake.Set()`** | 0.00 | 0.96 | **+0.96** |
| 所有者 `Run` 内未细分 | 0.00 | 0.54 | +0.54 |
| 消费循环内未细分 | 0.53 | 1.04 | +0.50 |
| **领取结果及归还槽** | 0.02 | 0.13 | **+0.11** |
| CAN 帧处理与流控 | 0.13 | 0.11 | −0.02 |
| **全进程 CPU** | **18.46** | **51.92** | **+33.45** |

按未舍入值计算，8 个热窗中成功归属到进程的采样差为 **20.15 µs/笔**。各组对账如下。差值和各阶段数均由原始数据独立计算后四舍五入。

| 组（运行顺序） | 完成数 A / B | 原生所有者 TID A / B | B 有消费者续体栈的 TID 数 | 全进程 B − A | 采样 B − A | 差额 |
|---|---|---|---:|---:|---:|---:|
| 1（AB） | 30,048 / 29,982 | 42836 / 41692 | 2 | 33.39 | 19.26 | 14.14 |
| 2（BA） | 30,037 / 29,927 | 28456 / 38672 | 3 | 27.23 | 22.63 | 4.60 |
| 3（BA） | 30,022 / 29,937 | 33860 / 34188 | 2 | 31.89 | 19.30 | 12.59 |
| 4（AB） | 30,061 / 29,933 | 46672 / 43284 | 2 | 41.31 | 19.43 | 21.88 |

源码可识别的提交差额中，**0.96 µs/笔** 带有 `SetEvent` 帧。所有者扫描差额中，**2.64 µs/笔** 带有就绪检查帧。线程池的 **8.14 µs/笔** 中，**5.90 µs/笔** 带有 `LowLevelLifoSemaphore.Block`。这三项是表中各行的子集。消费者续体可能在多个线程池线程上恢复，同一线程执行的其他工作仍保留其自身分类。

以 #77 的 **27.40 µs/笔** 为目标，优先验证消费者恢复涉及的线程池调度。下一轮可在相同提交、扫描和归还逻辑下，将消费者固定在独立线程并用可保留的信号唤醒。以无插桩的全进程 CPU 配对验收，同时测量读取 P99 与取消排空。当前采样能给出可见的调度成本，**13.30 µs/笔** 的差额仍缺少调用栈证据。

正式采集的 8 个热窗共完成 **239,947** 笔传输，**7,308** 个进程 CPU 采样全部带栈，8 个 ETL 均报告 **0** 个 ETW 事件丢失。含预热共校验 **552,261** 帧，各窗板卡与主机计数一致，配置恢复读回通过。

## 计数口径

沿用 #77 的同一板卡负载、零自旋配置和 Release 程序。A 为 #67 直接消费，B 为 #76 每轮注册一次取消回调的槽位凭据。四组按 AB、BA、BA、AB 运行，每个进程预热 2 秒后测量 8 秒。正式 WPR 采集全部结束后才开始解析。先导轮用于验证符号和线程归属。未插桩的 **34.40 µs/笔** 与目标差额 **27.40 µs/笔** 均来自 #77。[#77 逐组记录](../../session-task-delivery/slot-receipt/README.md)

每个 ETL 以对应 PID 的第二对窗口标记裁剪。B 的所有者在线程内发出一次 `SessionOwner` 事件，解析器读取 ETW 头的原生 TID，分别绑定预热和热会话。A 的直接循环在热窗口同步运行，起止标记的 TID 必须一致。B 消费者续体由同一条栈上的 `CanLoopbackStream` 的 `MeasureAsync.MoveNext` 和通道的 `SetCompletionAndInvokeContinuation` 识别。每个样本保留原生 TID、叶到根的完整符号栈和计数，归档可用于重新分类。[解析器](../report.cs) · [归档](profiles.zip)

按叶到根的顺序优先识别实际执行的提交、扫描和归还。`MultiEndpointSession.Wait` 单列，A、B 共有的原生提交、备用设置检查与结果查询也单列。通用的线程池调度和信号量栈只归到线程池。只能看见 `Run` 或 `MoveNext` 的样本分别保留为所有者或消费循环的未细分开销。内联会影响各阶段可识别的比例。[离线分类](analyze.py)

每类 CPU 等于该热窗样本数乘 ETL 采样间隔，再除以该窗实际完成的 USB 传输笔数。每个样本只进入一类。对账差额等于同窗全进程 CPU 减去全部已采样 CPU，可以为负。排序表使用四个组内差值的**算术平均**，使各行可以相加还原总差。另列全进程配对中位数供与 #77 对照。采样栈中 `Wait` 或 `Block` 的数值表示该栈占用的 CPU 时间。[微软 WPT 采样 CPU 说明](https://learn.microsoft.com/en-us/windows-hardware/test/wpt/cpu-analysis)

## 复算与采集

在仓库根目录执行。第一条命令可直接离线复算归档。重新上板时用管理员 PowerShell、空闲板卡和新的输出目录运行采集。八个 ETL 全部写完后，使用相同版本的解析器和 Windows / CLR 符号离线处理。

```powershell
$study = 'benchmarks/experiments/transfer-cpu/receipt-delivery'
python -B "$study/analyze.py" "$study/profiles.zip"
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
$dir = 'artifacts/new-receipt-delivery'
python -B "$study/capture.py" $dir
$env:_NT_SYMBOL_PATH = "srv*$($env:TEMP)\UsbSharpSymbols*https://msdl.microsoft.com/download/symbols"
Get-ChildItem "$dir/*.etl" | ForEach-Object {
    $prefix = Join-Path $_.DirectoryName $_.BaseName
    dotnet run --file "$study/../report.cs" -- $_.FullName "$dir/diagnostic.jsonl" "$prefix.resolved.gz" > "$prefix.resolved.json"
    if ($LASTEXITCODE) { throw "解析失败 $($_.Name)" }
}
python -B "$study/analyze.py" artifacts/new-receipt-profiles.zip --pack $dir
```
