# 默认与零自旋的 USB 真机对照

在 DM-USB2CANFD-S 上，将 .NET 11 工作线程信号量自旋次数从 1024 调为 0 后，普通 `ReadAsync` / `WriteAsync` 每笔 USB 传输少用 **63.22 µs 全进程 CPU**，四组均有节省。LibUsbDotNet 同样少用 **55.24 µs/笔**。同一宿主策略下，UsbSharp 对 LibUsbDotNet 的 CPU 效率比从默认配置的 **0.937 倍**变为零自旋的 **1.008 倍**。两种配置各有四组，均未达到 1.5 倍。

## 无插桩热窗口

| 库与宿主配置 | CPU（µs/笔） | 吞吐（帧/s） | 读取 P99（ms） | 取消至排空（ms） |
|---|---:|---:|---:|---:|
| UsbSharp，默认 | 113.26 | 6,901 | 3.027 | 0.288 |
| UsbSharp，零自旋 | 48.48 | 6,903 | 3.022 | 0.380 |
| LibUsbDotNet，默认 | 104.81 | 6,903 | 3.031 | 4,002.725 |
| LibUsbDotNet，零自旋 | 50.33 | 6,912 | 3.024 | 4,002.983 |

表中每格为四个热窗口的中位数。下表先在同一组内做差或相除，再取中位数。效率比为 `LibUsbDotNet CPU µs/笔 ÷ UsbSharp CPU µs/笔`。两套库共用同一个 `Task.WhenAny` 调用方。LibUsbDotNet 适配器在数据 IN 超时后检查取消，因而在这项负载下排空约需 4 秒。[逐窗记录](runs.jsonl) · [LibUsbDotNet 适配器](../../UsbSharp.LibUsbDotNetComparison/Program.cs)

| 配对指标 | 第 1 组 | 第 2 组 | 第 3 组 | 第 4 组 | 中位数 |
|---|---:|---:|---:|---:|---:|
| UsbSharp 默认 − 零自旋 CPU（µs/笔） | 65.95 | 60.49 | 57.44 | 69.99 | **63.22** |
| LibUsbDotNet 默认 − 零自旋 CPU（µs/笔） | 58.50 | 53.11 | 53.37 | 57.12 | **55.24** |
| 默认配置下的效率比 | 0.973 | 0.901 | 1.029 | 0.831 | **0.937** |
| 零自旋下的效率比 | 1.089 | 0.928 | 1.149 | 0.852 | **1.008** |

UsbSharp 的配对吞吐变化中位数为 **+3.18 帧/s**，读 P99 为 **−0.0036 ms**。四组的取消排空都稍长，配对差中位数为 **+0.0845 ms**。这项结果限于固件 `AUS 2.0.3 (386297c)`、Windows x64、.NET 11.0.0 的四笔数据 IN、一笔状态 IN 和一笔 OUT 回环负载。每个进程先预热 2 秒，再测 8 秒。十六个无插桩热窗口共完成 **478,944 笔 USB 传输**，含预热共核验 **1,104,793 帧**。各窗口逐帧序号、载荷及板端计数均通过，原配置已读回恢复。

## WPR 中的阻塞、唤醒和调度

两组额外的 UsbSharp 进程分别按「默认、零」和「零、默认」运行。在同一 PID 的第二对窗口标记之间采集所有线程的 CPU 栈。每笔采样 CPU = 样本数 × ETL 中的 1 ms 采样间隔 ÷ 该窗实际完成的传输数。四个热窗合计 **119,769 笔传输、8,423 个带栈样本、零丢事件**。无插桩测量和 WPR 完成后再离线解析。[热窗口栈、调度计数和诊断逐窗记录](profiles.zip) · [复算与分类](profiles.py)

| 诊断指标（µs/笔） | 默认 | 零自旋 | 零 − 默认 | 两次配对差 |
|---|---:|---:|---:|---|
| 信号量等待中的 `ThreadNative_SpinWait` | 59.263 | 0.017 | **−59.247** | −59.21、−59.29 |
| 信号量阻塞路径 `Block / WaitOnAddress` | 7.979 | 10.807 | **+2.828** | +3.04、+2.61 |
| 唤醒等待线程 `MaybeWakeWaiter / WakeByAddress` 等 | 3.005 | 3.124 | **+0.120** | +0.06、+0.18 |
| 工作线程分派和任务完成发布 | 1.803 | 1.687 | **−0.116** | −0.17、−0.06 |
| 其余信号量路径 | 0.801 | 0.635 | −0.167 | −0.17、−0.16 |
| 其余 CPU 样本 | 25.040 | 26.473 | +1.433 | +3.49、−0.62 |
| 全部采样 CPU | 97.892 | 42.743 | −55.149 | −52.96、−57.34 |
| 进程计时减采样的余额 | 21.828 | 9.711 | −12.117 | −5.72、−18.51 |
| WPR 窗口全进程 CPU | 119.719 | 52.453 | −67.266 | −58.68、−75.85 |

默认两窗分别有 1,772 和 1,778 个自旋样本，零自旋两窗分别有 1 和 0 个。剩余一个样本落在 `LowLevelLifoSemaphore.WaitAsWaiter → ThreadNative_SpinWait`。分类沿用 #70 的自旋栈签名，然后依次匹配唤醒、阻塞和调度，确保每个样本只计一次。`Block` 一行计入线程在 CPU 上执行等待逻辑的时间。唤醒只统计能从调用栈辨认的唤醒操作，每个诊断进程只有一个热窗，约 0.1 µs/笔的小差值只作为描述性结果。主指标取独立无插桩窗口的 63.22 µs/笔。[上一轮 60.55 µs/笔的采样差值](../transfer-cpu/README.md)

| 进程所有线程的内核事件（次/万笔传输） | 默认 | 零自旋 | 零 − 默认 |
|---|---:|---:|---:|
| 线程切出并进入等待 `CSwitch` | 32,095 | 38,815 | +6,720 |
| 目标线程变为可运行 `ReadyThread` | 32,394 | 38,918 | +6,525 |
| 调度器切入该进程的线程 `CSwitch` | 32,533 | 38,977 | +6,445 |

事件按线程在事件发生时所属的进程统计。零自旋时两组都出现更多等待、就绪和切入事件，采样中阻塞路径的 CPU 随之增加。该板卡上的全进程净节省仍有 57.44～69.99 µs/笔。所有数字都来自同一套组包和校验负载。[WPR 采集配置](scheduler.wprp)

## 复测

仓库根目录下准备 .NET 11 x64、Python 3、WinUSB 板卡和原生 `artifacts/libusb-c/libusb-1.0.dll`。程序通过 `dotnet exec --runtimeconfig` 给独立子进程加载配置。两个配置文件只相差一个数值属性 `System.Threading.ThreadPool.UnfairSemaphoreSpinLimit=0`，每个进程在热窗外读取工作线程信号量的 `_maxSpinCount`、PID、运行时版本及实际加载的 UsbSharp DLL 哈希。两个库均使用 Release 构建和同一份 `UsbSharp.dll`，SHA-256 为 `732f2dc482e6fbb3df069aeed8b1a79ab5217cf10df094fc1ec795926ac5daf8`。[采集及复算脚本](study.py)

```powershell
$study = 'benchmarks/experiments/threadpool-spin'
python -B "$study/study.py" "$study/runs.jsonl"
python -B "$study/profiles.py"

# 新一轮无插桩测量
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
python -B "$study/study.py" artifacts/new-spin-main.jsonl --collect

# 在管理员 PowerShell 中另采 WPR，使用新的输出路径
python -B "$study/study.py" artifacts/new-spin-diag.jsonl --collect --traces artifacts/new-spin-etls
$env:_NT_SYMBOL_PATH = "srv*$($env:TEMP)\UsbSharpSymbols*https://msdl.microsoft.com/download/symbols"
Get-ChildItem artifacts/new-spin-etls/*.etl | ForEach-Object {
    $prefix = Join-Path $_.DirectoryName $_.BaseName
    dotnet run --file benchmarks/experiments/transfer-cpu/report.cs -- $_.FullName artifacts/new-spin-diag.jsonl "$prefix.json.gz" > "$prefix.json"
    if ($LASTEXITCODE) { throw "解析失败 $($_.Name)" }
}
python -B "$study/profiles.py" artifacts/new-spin.zip --pack artifacts/new-spin-diag.jsonl artifacts/new-spin-etls --main artifacts/new-spin-main.jsonl
```
