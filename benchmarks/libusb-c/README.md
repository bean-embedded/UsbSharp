# C + 原生 libusb 回环基准

这个独立的 C11 程序通过 `libusb-1.0.dll` 驱动 DM-USB2CANFD-S。它沿用 UsbSharp 的 CAN0 外部回环负载。`0x01` 每批最多写 7 条 FD+BRS 帧，`0x81` 以 4096 B 请求接收，`0x83` 返回 credit 和板卡统计。程序逐帧验证回传序号和 64 B CAN 载荷。三个端点分别复用一个 `libusb_transfer` 和一个缓冲区，由同一个事件循环处理完成。

在 Windows x64 上安装 MinGW-w64 GCC，并解压 [libusb 1.0.30 官方发行包](https://github.com/libusb/libusb/releases/tag/v1.0.30)。构建脚本链接其中的 `VS2022/MS64/dll/libusb-1.0.lib`，并把相应的 DLL 放在 EXE 旁边。这与 .NET P/Invoke 对照所用的 DLL 一致。

在仓库根目录运行以下命令。参数依次为测量秒数、帧窗口、`0x81` 的 `RAW_IO` 设置。

```powershell
$bench = ./benchmarks/libusb-c/build.ps1 -LibUsbRoot 'artifacts/libusb-1.0.30'
& $bench 10 14 raw-off
& $bench 10 14 raw-on
```

运行前连接一台板卡并关闭其他上位机。外部回环会向 CAN 线发送标准 ID `0x123`。测量结束或按 Ctrl+C 时，程序等待 libusb 完成取消，再恢复 CAN0 原位定时、模式、使能状态和看门狗设置。

2026-12-02，在 AUS 2.0.0 板卡上用 x64 GCC 15.2.0 `-O2` 实测。仲裁段 1 Mbit/s，数据段 5 Mbit/s，每组测两轮，每轮 10 秒。四轮实际发送及校验回读共 276,283 帧，板卡和主机均未记录丢失或重复。每轮回读的原配置一致，CAN0 恢复为禁用。

| `RAW_IO` | 有效帧/s | USB IN MiB/s | IN 读取 P99（ms） | 进程 CPU（s） | 取消排空（ms） |
|---|---:|---:|---:|---:|---:|
| 关 | 6905.1–6912.0 | 0.527–0.527 | 0.795–0.805 | 0.672–0.688 | 0.133–0.180 |
| 开 | 6901.7–6903.9 | 0.527–0.527 | 0.791–0.803 | 0.641–0.703 | 0.098–0.136 |

速率按窗口内观察到的 USB 完成计算。延迟取前 4096 个非空 IN 完成，从提交到事件循环读取到结果。进程 CPU 统计窗口内用户态与内核态时间之和。排空统计从请求取消到所有回调收尾。发送和回读总数包含测量窗口结束后收到的尾帧。

上一轮 .NET P/Invoke 调用同一 DLL 的 CPU 时间为 3.73–4.39 s（开）和 4.08–4.34 s（关）。两者吞吐接近。C 版同时改变了 transfer 复用和完成调度，CPU 差值反映两套基准的整体开销。上一轮结果见 [PR #25](https://github.com/bean-embedded/UsbSharp/pull/25)。

原生接口参考 [libusb 异步 I/O](https://libusb.sourceforge.io/api-1.0/group__libusb__asyncio.html) 和 [v1.0.30 头文件](https://github.com/libusb/libusb/blob/v1.0.30/libusb/libusb.h)。

诊断 `0x83` 状态包时，在上述命令末尾加 `trace-status`，例如 `& $bench 60 14 raw-off trace-status`。程序在每次向 libusb 提交 `0x83` 读取前用 `A5` 填满接收区，收到完成通知后按实际长度解析。遇到无效包会输出长度、当前会话、下一序号及原始字节，排空并恢复 CAN0。异步缓冲区从提交至回调返回的所有权规则见 [libusb 异步 I/O 文档](https://libusb.sourceforge.io/api-1.0/group__libusb__asyncio.html)。

## 与 UsbSharp 固定线程模式的对照

2026-12-03 在 DM-USB2CANFD-S（AUS 2.0.3）上，用同一个提交 `ef2138b` 比较 UsbSharp 异步、UsbSharp 同步工作线程和 C/libusb 1.0.30。三种实现都用 CAN0 外部回环、64 B FD+BRS、14 帧窗口、每次最多组包 7 帧、4096 B 单槽 IN 和 `raw-off`。每种预热 2 秒后，六组遍历三种实现的全部执行次序，每次启动独立进程，测量 10 秒。各轮核对了固件版本、80 MHz 时钟、CAN 位定时、原始配置和恢复日志。[逐轮指标和二进制标识](csharp-workers.jsonl)

| 六组中位数 | UsbSharp 异步 | UsbSharp 同步工作线程 | C/libusb |
|---|---:|---:|---:|
| 窗口内进程托管分配（B） | 21,764,124 | 10,296 | 不适用 |
| 每笔完成的 USB 传输分摊的托管分配（B） | 584.00 | 0.276 | 不适用 |
| 有效吞吐（帧/秒） | 6,877.6 | 6,882.3 | 6,876.7 |
| 10 秒内进程 CPU 时间（秒） | 4.938 | 2.211 | 1.219 |
| RX 延迟 P99（ms） | 0.847 | 0.810 | 0.817 |
| 停止至排空（ms） | 7.07 | 11.21 | 0.17 |

`usbsharp-workers` 是对照程序的可选模式。它分别为数据 IN、状态 IN 和 OUT 保留一个工作线程，各自调用库的 `Read` 或 `Write`。库按会话复用最多四个空闲的同步请求事件。收发循环直接从三个槽读取结果，控制命令仍然使用异步 API。每次收尾会中止该会话的挂起管道，等待线程退出并恢复管道超时。C 版由单一 libusb 事件循环消费三个端点的完成通知。

两种 C# 模式共用组包、流控、计时和校验代码。三种实现都在窗口开始前按相同容量预留序号位图，10 秒时位图为 28,672 B。每笔分配按整个 .NET 进程的窗口分配量除以窗口内完成的 USB 传输数计算。预分配缓冲区、工作线程的栈和原生堆开销另计，实验未采集 C/libusb 的原生堆分配。上一批异步结果使用会随帧数增长的 `HashSet` 校验序号，所以这里重新实测了异步基线。

六轮正式测量中，两种 C# 模式和 C 版分别校验 412,481、413,096 和 412,702 帧。主机与板卡计数逐轮一致，均无丢帧、重复、板卡发送失败或丢弃。固定线程模式每轮托管分配范围为 10,296～10,352 B，CPU 中位数为 C 版的 1.81 倍。本表的排空计时遵循各自程序的取消方式。

独立的 60 秒延长测试完成了 224,996 笔 USB 传输，窗口内进程共分配 10,664 B，平均 0.047 B/笔。415,428 帧通过校验，板卡配置已恢复。

从仓库根目录复测，使用同一块板卡依次执行各模式。

```powershell
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
$app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
$native = ./benchmarks/libusb-c/build.ps1 -LibUsbRoot artifacts/libusb-1.0.30
dotnet $app usbsharp 10
dotnet $app usbsharp-workers 10
& $native 10 14 raw-off
```
