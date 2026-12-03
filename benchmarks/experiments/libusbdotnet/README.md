# UsbSharp 与 LibUsbDotNet 的 CAN FD 回环对照

2026-12-03，在 DM-USB2CANFD-S（AUS 2.0.3）上，UsbSharp 和 LibUsbDotNet 3.0.224 均完成持续收发。六轮中 UsbSharp 有五轮帧率稍高，六轮的进程托管分配均高于 LibUsbDotNet。用于 Windows 上这项业务时，当前最明确的优化目标是降低每笔异步传输的分配量。[逐轮结果](aus-2.0.3-x64.jsonl)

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
