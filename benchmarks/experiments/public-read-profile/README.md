# 正式 ReadAsync 的 CPU 和读取 P99 复测

比较 #59 前的 `4ecc847` 与修复提交 `adc160b`。远端合并提交 `5f21dbd` 和 `adc160b` 的库与基准源码相同。两端均在 DM-USB2CANFD-S（AUS 2.0.3，固件 `386297c`）上使用公开 `ReadAsync` / `WriteAsync`、RAW_IO 关闭、4096 B 数据 IN、深度 4、14 帧发送窗口及最多 7 帧组包。每个新进程重开设备两次，每轮发帧 4 秒，使用第二轮比较热态表现。

## 八组交替顺序对照

| 热态窗口中位数 | `4ecc847` | `adc160b` | 同组差值中位数（修复减基线） |
|---|---:|---:|---:|
| 进程 CPU（ms/4 s） | 1,976.6 | 2,132.8 | +101.6 |
| CPU（ms/万笔 USB 传输） | 1,331.3 | 1,430.1 | +87.8 |
| 读取 P99（ms） | 3.094 | 3.061 | -0.019 |
| 吞吐（帧/s） | 6,843.2 | 6,859.8 | +5.3 |
| 托管分配（B/笔） | 584.2 | 586.2 | +0.2 |

两种构建各有四次先测和四次后测。八组中，修复构建的 CPU 五组较高、两组较低、一组持平。P99 三组较高、五组较低。最大 P99 分别为基线 5.245 ms（第 3 组）和修复版 7.463 ms（第 8 组）。各轮 P99 从最多 4096 个窗口内提交、非空且按队首顺序交付的数据 IN 请求计算，包含排队时间。上轮观察到的 3.146 → 4.613 ms 中位数升幅未在此次复现。32 次回环共校验 873,211 帧，全部恢复 CAN0 原配置与使能状态。[逐轮数据与程序集哈希](paired.jsonl) · [上轮三种构建的记录](../merged-read-depth/runs.jsonl)

## 热态 CPU 采样

每个构建运行四个独立进程，dotTrace 只在第二轮发送窗口采集 ThreadCycleTime。修复版本的进程 CPU 在这四组中两组较高、两组较低。基线与修复版本的函数自身采样权重，在线程池低层等待函数上分别为 83.3%、83.8%，在 `WaitHandle.WaitAnyMultiple` 上分别为 8.7%、8.5%（各构建四份快照的中位数）。这些栈覆盖等待与唤醒边界。要把约 102 ms 的配对 CPU 差值归因到某个读请求，还缺少线程切换和请求完成时间的对应记录。

另用 EventPipe 分别记录两个版本各一个进程的线程调用栈，仅分析 `UsbSharp-Benchmark` 标记的第二轮窗口。两份跟踪中均观察到 `UsbDevice.ReadAsync → TransferAsyncCore → OverlappedRequest.StartWithNotifications → PipeSubmission.Submit → WinUsb_ReadPipe`。这些采样用于核对执行路径。栈的样本数按线程统计，包含等待时间。诊断进程不参与上表的无采样配对。#59 的异常重查定时器属于通过 `USBSHARP_READ_SESSION` 启用的实验会话，本次测量清除了该变量。[托管调用栈及对应的窗口结果](managed-stacks.jsonl)

## 复测

使用 .NET 11、Windows x64、同一块板卡和仓库现有的 dotTrace 工具。分别检出 `4ecc847`、`adc160b`。清除 `USBSHARP_READ_SESSION` 与 `USBSHARP_FRAME_LATENCY` 环境变量。先在两个干净检出中用 `dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release` 构建，再交替调用各自的 `UsbSharp.LibUsbDotNetComparison.exe usbsharp 4 2 --read-depth 4`，奇数组基线先测，偶数组修复版先测。

CPU 诊断使用另外两个构建。对每个检出执行 `git apply <hot-profile.patch>`，用 `-p:UsbSharpCpuProfile=true` 重新编译到独立输出目录。运行 `dotTrace.exe start --profiling-type=Sampling --time-measurement=ThreadCycleTime --use-api --no-check-for-updates --propagate-exit-code --save-to=<独立快照.dtp> -- <比较程序.exe> usbsharp 4 2 --read-depth 4`，每个版本取四份快照。使用 Reporter 的全函数 pattern 导出 `OwnTime`。`cpu-functions.jsonl` 按进程记录函数自身采样权重，单位为毫秒。[第二轮采样开关](hot-profile.patch) · [带采样的窗口计数](profile.jsonl) · [函数自身权重](cpu-functions.jsonl)

线程栈跟踪使用未启用 dotTrace 的 Release 构建。执行 `dotnet-trace collect --profile dotnet-sampled-thread-time --providers UsbSharp-Benchmark --output <文件.nettrace> -- <比较程序.exe> usbsharp 4 2 --read-depth 4`，再执行 `dotnet run --file report-sampled-stacks.cs -- <文件.nettrace>`，导出最频繁的十条含 UsbSharp 帧的栈。
