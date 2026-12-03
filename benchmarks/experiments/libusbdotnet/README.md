# UsbSharp 与 LibUsbDotNet 的 CAN FD 回环对照

## 正式异步接口在两种读取深度下的对照

2026-12-03 在 DM-USB2CANFD-S（AUS 2.0.3，固件 `386297c`）上实测 UsbSharp 和 LibUsbDotNet 3.0.224 / libusb 1.0.30 的公开 `ReadAsync` 和 `WriteAsync`。两边共用收发、组包和校验循环，USB 数据 IN 每笔 4096 B，状态 IN 和数据 OUT 各一笔在途。深度 4 为同一数据端点连续投递四笔读取，每笔有独立缓冲区，按提交顺序消费短读并重投。构建为 `64b50dd`，Windows x64，.NET 11.0.0。[逐轮记录及程序集哈希](async-read-depth.jsonl)

| 数据 IN 深度 | 实现 | 托管分配（B/笔） | 吞吐（帧/s） | 进程 CPU（s/10 s） | RX P99（ms） |
|---:|---|---:|---:|---:|---:|
| 1 | UsbSharp | 584.8 | 6,888.2 | 4.758 | 0.834 |
| 1 | LibUsbDotNet | 709.5 | 6,866.8 | 4.297 | 0.807 |
| 4 | UsbSharp | 585.4 | 6,873.5 | 4.680 | 3.041 |
| 4 | LibUsbDotNet | 718.3 | 6,876.3 | 4.648 | 3.054 |

表中每格为 6 个独立进程窗口的中位数。每笔托管分配先用本轮整个进程的 `ProcessAllocatedBytes / WindowTransfers` 计算，分母包含数据 IN、状态 IN 和数据 OUT。数值包含库、适配器和共用的基准循环。深度 1 和 4 的中位数分别比 LibUsbDotNet 低 17.6%、18.5%，逐对比较分别有 6/6 和 6/6 组分配较低。RX P99 包含从提交到协调循环按序取结果的排队时间，每轮最多取 4096 个非空读样本。

两种深度的吞吐中位数相差均低于 0.4%。与 LibUsbDotNet 相比，UsbSharp 在深度 1 时的进程 CPU 时间多 10.7%，深度 4 时多 0.7%。

CAN0 外部回环采用 64 B CAN FD 帧、5 Mbit/s 数据段、14 帧发送窗口，每个 USB 包最多 7 帧，RAW_IO 关闭。四种组合先各预热 2 秒，再交替深度和库的顺序，每轮独立启动进程测量 10 秒，每种库在每个深度均有 3 次先测和 3 次后测。24 个正式窗口校验 1,650,734 帧，含预热共 1,705,367 帧。每轮主机与固件计数相等，缺失、重复、固件失败和丢弃均为零，CAN0 的原配置和使能状态均已恢复。

深度对照中的 LibUsbDotNet 数据 IN 使用 5 秒超时，一次 `ReadAsync` 对应一次原生提交，空读超时后由调用方收尾。这样可以防止四个槽各自超时重投导致提交顺序改变。两种深度使用相同策略。停止后适配器要等已经投递的读取结束，`DrainMilliseconds` 包含空闲超时的剩余时间。CPU、分配、吞吐和 P99 都在停止前的发送窗口内计量。[对照适配器](../../UsbSharp.LibUsbDotNetComparison/Program.cs) · [共用测量循环](../../UsbSharp.Benchmarks/CanLoopbackStream.cs)

使用官方 libusb 1.0.30 x64 DLL，在仓库根目录运行。`-Report` 需指定新文件名。

```powershell
./scripts/compare-libusbdotnet.ps1 -CompareReadDepths -Pairs 6 -Seconds 10 `
    -LibUsbDll artifacts/libusb-1.0.30/VS2022/MS64/dll/libusb-1.0.dll `
    -Report artifacts/managed-depth-repeat.jsonl
```

## 合并完成任务与复用等待注册

2026-12-03 在 DM-USB2CANFD-S（AUS 2.0.3）上，UsbSharp 新版在六组中每组的托管分配都低于 LibUsbDotNet。每笔分配取测量窗口的进程托管分配总字节数除以完成的 USB 传输数，包含组包、回环校验及各自的适配代码。[逐轮数据及构建标识](async-managed-allocations.jsonl)

| 六组中位数 | UsbSharp 旧版 `5ce7720` | UsbSharp 新版 `463d75d` | LibUsbDotNet 3.0.224 / libusb 1.0.30 |
|---|---:|---:|---:|
| 每笔 USB 传输分摊的托管分配（B） | 1,432.7 | 646.6 | 762.8 |
| 10 秒托管分配（十进制 MB） | 53.52 | 24.01 | 28.48 |
| 10 秒内进程 CPU 时间（秒） | 5.781 | 5.398 | 5.258 |
| 有效吞吐（帧/秒） | 6,896.3 | 6,847.6 | 6,878.6 |
| RX 延迟 P99（ms） | 0.8604 | 0.8533 | 0.8347 |
| 停止至排空（ms） | 9.05 | 5.89 | 250.37 |

新版每笔分配比旧版少 54.9%，比 LibUsbDotNet 少 15.2%，六次测得 646.1～646.9 B/笔。相比 LibUsbDotNet，有效吞吐低 0.45%，CPU 时间高 2.7%，RX P99 高约 0.019 ms。LibUsbDotNet 的排空时间包含对照适配器设置的 250 ms 空闲读取超时。

每次异步读写共用一个结果任务。每个在途请求独占一个自动复位事件，事件只有一个线程池等待者。收到通知后，库用 `WinUsb_GetOverlappedResult`（`bWait=false`）查询实际完成状态，才解除缓冲区固定并退出设备的在途计数。每个会话最多缓存四个空闲事件及其等待注册，并发请求可以超过四笔。定向取消和完成查询在同一把请求锁内使用 `OVERLAPPED`。可对照 [Microsoft 的 WinUsb_GetOverlappedResult 文档](https://learn.microsoft.com/windows/win32/api/winusb/nf-winusb-winusb_getoverlappedresult) 和 [CancelIoEx 文档](https://learn.microsoft.com/windows/win32/api/ioapiset/nf-ioapiset-cancelioex)。

复测使用上述两个提交的独立 Release x64 构建，均用 .NET 11。CAN0 外部回环使用 64 B CAN FD 帧，窗口 14 帧，每包最多 7 帧，IN 缓冲区 4096 B、深度 1、RAW_IO 关闭。每种实现预热 2 秒，随后遍历三种实现的全部六种次序，每轮独立启动进程并测量 10 秒。用各自的对照程序运行 `usbsharp 10`，用旧版对照程序运行 `libusbdotnet 10 <libusb-1.0.dll 路径>`。三个版本共完成 18 轮正式测量，依次校验 413,682、411,122、412,572 帧。各轮主机和固件计数一致，缺失、重复、固件失败或丢弃均为零。每次结束均读回原位定时和模式并恢复原使能状态。

另外各采集了一轮 10 秒 GC 分配跟踪。旧版的等待协调状态机、收尾状态机、等待信号任务和可取消等待合计采样到约 23.3 MB，新版的采样总量为 24.26 MB，其中基准程序约占 9.14 MB。逐轮文件中的 `AllocationTrace` 记录保留了采样分组。这两轮未计入中位数。

候选版本在真机上另通过 10,000 次定向取消和 1,000 次关闭，每次关闭时有四笔挂起读取。最后重开板卡，读回的固件版本一致。

## 初次回环对照

2026-12-03，在 DM-USB2CANFD-S（AUS 2.0.3）上，UsbSharp 和 LibUsbDotNet 3.0.224 均完成持续收发。六轮中 UsbSharp 有五轮帧率稍高，六轮的进程托管分配均高于 LibUsbDotNet。当时的主要差距是每笔异步传输的托管分配。[逐轮结果](aus-2.0.3-x64.jsonl)

| 正式轮次的中位数 | UsbSharp | LibUsbDotNet |
|---|---:|---:|
| 有效帧率（帧/秒） | 6,885.3 | 6,848.4 |
| 10 秒窗口的进程 CPU 时间（秒） | 6.008 | 5.227 |
| 10 秒窗口的进程托管分配（十进制 MB） | 60.51 | 28.36 |
| 每笔窗口内完成的 USB 传输分摊的托管分配（B） | 1,619 | 763 |
| RX 完成延迟 P99（ms） | 0.868 | 0.823 |
| 发出停止信号后等待在途请求结束（ms） | 8.65 | 250.31 |

每种库在独立的 .NET 11.0.0 Release x64 进程中运行，使用同一个 WinUSB 设备接口。LibUsbDotNet 使用其公开的 `ReadAsync` 和 `WriteAsync`，底层为 libusb 1.0.30。原生函数只用于在配置时关闭 `RAW_IO`。LibUsbDotNet 3.0.224 位于独立的对照项目中。[NuGet 包](https://www.nuget.org/packages/LibUsbDotNet/3.0.224) · [对应版本的源码](https://github.com/LibUsbDotNet/LibUsbDotNet/tree/a89bc81569327840e98a2c30207e5b74bbc97b3a/src/LibUsbDotNet/LibUsb)

两边共用同一套 CAN0 外部回环程序，使用 64 B CAN FD 载荷、5 Mbit/s 数据段、14 帧在途窗口，单次 OUT 最多组 7 帧。数据 IN 缓冲区为 4096 B，读取深度为 1。每边各预跑一次 2 秒，随后交替先后顺序测六对，每次发帧 10 秒。正式轮次 UsbSharp 校验 413,205 帧，LibUsbDotNet 校验 410,746 帧。十二次测量的主机发送、回读以及固件的接收、发送完成计数均一致，缺失、重复、固件丢弃和 TX 失败均为零。所有进程都完成了通道配置恢复。

表中数值先在各轮独立计算，再取六轮中位数。RX P99 从窗口内提交与观察到完成的前 4096 笔非空数据 IN 得到。分配量包含整个测量循环和协议处理。按笔分摊时用各轮的分配量除以同一轮的数据 IN、状态 IN 和数据 OUT 完成数。帧率范围分别为 6,862～6,912 和 6,784～6,871 帧/秒。CPU 时间范围分别为 5.06～6.91 和 4.03～6.00 秒，UsbSharp 在六对中的四对使用更多 CPU 时间。

停止策略影响最后一项。UsbSharp 对在途请求使用逐笔取消。LibUsbDotNet 的公开 `ReadAsync(Memory<byte>, int timeout)` 通过超时结束空闲读取，对照程序选择 250 ms，空读超时后检查停止信号，然后按需续读。两边都等原任务结束才归还缓冲区。测得的 250 ms 随适配器的超时参数而变。[LibUsbDotNet 读取接口](https://github.com/LibUsbDotNet/LibUsbDotNet/blob/a89bc81569327840e98a2c30207e5b74bbc97b3a/src/LibUsbDotNet/LibUsb/UsbEndpointReader.Async.cs)

从仓库根目录复测。传入官方 x64 libusb 1.0.30 DLL，指定一个新的报告路径。脚本记录驱动、USB 位置、电源计划及原生 DLL 的 SHA-256，完成全部轮次后写入 `Completed`。

```powershell
./scripts/compare-libusbdotnet.ps1 -LibUsbDll artifacts/libusb-c/libusb-1.0.dll -Report artifacts/comparison-01.jsonl
```

## 异步传输的托管分配栈

2026-12-03 使用同一块 AUS 2.0.3 板卡和上述回环负载，交替采集三对 10 秒的 `gc-verbose` 跟踪。两边分别校验 206,052 和 205,452 帧，六轮的主机与板卡计数一致，CAN0 均已恢复。报告保存被测程序集的 `AssemblyInformationalVersion`、UsbSharp DLL 的 SHA-256、运行时和进程架构，便于对照后续构建。本次使用 .NET 11.0.0 x64，程序集版本对应提交 `090566a`。[逐轮指标与分配分组](allocation-profile.jsonl)

进程实际分配量除以窗口内的 USB 完成数，三轮中位数分别是 UsbSharp **1,617 B/笔**、LibUsbDotNet **763 B/笔**。下表按 `GCAllocationTick` 栈估算 UsbSharp 各部分的分配量。每个样本只归入一组，各组按轮独立归一化并取中位数。

| UsbSharp 分配来源 | 估算 B/笔 |
|---|---:|
| 请求对象、事件、托管句柄、请求结果任务等存储 | 300 |
| `UsbDevice` 投递及查询所用的闭包和委托 | 275 |
| `EventCompletionCoordinator.RunAsync` 异步状态机 | 224 |
| 线程池等待注册 | 158 |
| 等待信号对象及其任务 | 123 |
| `UsbDevice.CompleteRequestAsync` 收尾状态机 | 123 |
| 支持取消的等待任务 | 89 |
| 回环基准自身 | 245 |

LibUsbDotNet 路径里，库内部约 360 B/笔，对照程序的异步适配器约 156 B/笔，回环基准自身约 254 B/笔。类型名可能随运行时和 JIT 内联变化，逐轮报告保留了无法归因的样本。下一项可以单独比较 `TransferAsyncCore` 的闭包与委托分配，再核对取消、关闭排空、CPU 和 P99。表中数值是采样估算，实际可节省的字节数需要改动前后实测。

从仓库根目录运行以下命令采集一对。`--detail` 按最近的库或基准栈帧及分配类型归类，脚本只统计回环测量窗口内的事件。

```powershell
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
$app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
dotnet $app --identity
foreach ($mode in 'usbsharp','libusbdotnet') {
    $runArgs = @($app, $mode, '10')
    if ($mode -eq 'libusbdotnet') { $runArgs += 'artifacts/libusb-c/libusb-1.0.dll' }
    $trace = "artifacts/$mode-alloc.nettrace"
    ./artifacts/profile-tools/dotnet-trace.exe collect --profile gc-verbose --providers 'UsbSharp-Benchmark:0xFFFFFFFFFFFFFFFF:4' --output $trace --show-child-io -- dotnet @runArgs
    if ($LASTEXITCODE) { throw "$mode 采集失败" }
    dotnet run --file scripts/report-event-profile.cs -- $trace --detail
}
```

## 异步投递委托优化

2026-12-03 在同一台 DM-USB2CANFD-S（AUS 2.0.3）上比较 `20153ad`、`c5a8ad5` 和 LibUsbDotNet 3.0.224（libusb 1.0.30）。新版在会话内复用完成查询和定向取消委托。投递使用静态委托，每笔传输独立保存端点、取消令牌、恢复状态和接纳结果。[逐轮测量与分配栈分组](async-transfer-delegates.jsonl)

三种实现使用相同的 64 B CAN FD、14 帧窗口、`raw-off` 和 4096 B 单槽 IN 配置。分别预跑 2 秒后进行六组测量，每组按三种实现的一种排列依次运行，各自独立启动 Release x64 进程并持续发帧 10 秒。六组覆盖全部六种执行次序。`base` 对应旧版，`candidate` 对应新版。

| 正式轮次中位数 | UsbSharp 旧版 | UsbSharp 新版 | LibUsbDotNet |
|---|---:|---:|---:|
| 每笔窗口内完成传输分摊的进程托管分配（B） | 1,616.5 | 1,436.8 | 762.3 |
| 10 秒内进程托管分配（十进制 MB） | 60.30 | 53.63 | 28.41 |
| 10 秒内进程 CPU 时间（秒） | 6.234 | 5.750 | 4.969 |
| 有效吞吐（帧/秒） | 6,878.2 | 6,888.4 | 6,874.4 |
| RX 延迟 P99（ms） | 0.8824 | 0.8448 | 0.8356 |
| 发出停止信号至排空（ms） | 10.44 | 9.42 | 250.36 |

新版在六组中每组的每笔分配量均低于旧版，两者中位数相差 179.7 B（11.1%）。CPU 和 P99 各有五组降低。新版各轮 CPU 时间范围为 5.14～7.98 秒，旧版为 5.31～7.48 秒。三种实现的正式轮次分别校验 411,907、413,234、412,474 帧，主机与固件计数逐轮一致，缺失、重复和固件丢弃均为零。LibUsbDotNet 的排空时间包含适配器设置的 250 ms 空闲读取超时。

另对新旧版各采集一次 10 秒 `gc-verbose` 跟踪。用相同的 `--detail` 分组规则，投递状态、闭包和委托合计由约 249 B/笔降至 77 B/笔。这个数字由分配采样估算，表中的分配量来自进程累计计数。新版另通过 10,000 次单笔取消和 1,000 次带四笔挂起读取的关闭测试，每次关闭后等待 10 ms 再次打开，最终重开时读回相同固件版本。

复测时分别从上面两个提交构建 `benchmarks/UsbSharp.LibUsbDotNetComparison`。用各自的 DLL 运行 `usbsharp 10`，并用旧版对照程序运行 `libusbdotnet 10 <原生 DLL 路径>`。报告的 `Builds` 保存两个 `--identity` 的结果，`Group=0` 为预热。`AllocationTrace` 单列额外的两次采样。
