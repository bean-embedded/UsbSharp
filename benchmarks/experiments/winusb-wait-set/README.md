# WinUSB 多端点完成事件实测

在 Windows x64、.NET 11.0.0 上，使用 DM-USB2CANFD-S（AUS 2.0.3）比较三种完成通知方式。固定线程模式为每个端点启动一个阻塞线程。实验原型在发包循环内调用 `WaitHandle.WaitAny`，由同一个线程处理三个在途请求。C 版使用 libusb 1.0.30 的事件循环。

单线程原型接收一组端点，每个槽分别持有手动复位事件、固定的 `OVERLAPPED` 和缓冲区。收发前沿用会话的端点校验、RAW_IO 检查及在途计数。结果查询使用初始接口句柄。取消按每笔原生请求调用 `CancelIoEx`，取得终态后才释放缓冲区。原型只在独占测试会话内使用。[实验补丁](prototype.patch)

## 负载与计量

两组负载分别允许 14 帧、7 帧在途，载荷均为 64 B CAN FD，每个 USB 包最多 7 帧，数据 IN 请求 4096 B、深度 1，RAW_IO 关闭。每个窗口先让每种实现各预热 2 秒，再按三种实现的六种排列各测一组。每次启动独立进程，持续发帧 10 秒。报告采用六个正式轮次的中位数。原始记录包含每次的构建、固件、位定时、校验计数和跑分。[14 帧窗口](window-14.jsonl) · [7 帧窗口](window-7.jsonl)

每笔分配采用测量窗口内整个 .NET 进程的托管分配字节数除以已完成的 USB 传输数。接收 P99 来自窗口内至多 4096 次非空数据 IN 完成。`WaitCalls` 与 `SignaledWaits` 统计 C# 协调循环进入等待以及因信号返回的次数。内核调度器的上下文切换数需要另外采集。停止至排空包含各程序实际执行的取消和收尾路径。

## 测量结果

| 窗口 | 实现 | 10 秒进程 CPU（s） | 吞吐（帧/s） | RX P99（ms） | 停止至排空（ms） | 托管分配（B/笔） |
|---|---|---:|---:|---:|---:|---:|
| 14 帧 | C# 固定线程 | 2.063 | 6,866 | 0.817 | 10.93 | 0.278 |
| 14 帧 | C# 单线程原型 | 1.414 | 6,877 | 0.830 | 8.76 | 0.277 |
| 14 帧 | C/libusb | 1.070 | 6,894 | 0.808 | 0.16 | 不适用 |
| 7 帧 | C# 固定线程 | 2.180 | 6,840 | 0.811 | 10.64 | 0.277 |
| 7 帧 | C# 单线程原型 | 1.438 | 6,848 | 0.813 | 9.56 | 0.277 |
| 7 帧 | C/libusb | 1.109 | 6,882 | 0.821 | 0.16 | 不适用 |

单线程原型在全部 12 组配对中 CPU 时间均低于固定线程。14 帧和 7 帧窗口的中位数分别下降 31.4% 和 34.0%，比 C/libusb 高 32.1% 和 29.6%。两种窗口的单线程托管分配中位数均为每 10 秒 10,328 B。14 帧窗口有两轮为 16,520 B。

固定线程与单线程的协调循环每 10 秒因信号返回的次数，在 14 帧窗口分别为 37,212 和 35,679，在 7 帧窗口分别为 37,230 和 35,770（中位数四舍五入）。减少的线程交接与 CPU 降低同时发生。原型也复用 OVERLAPPED、缓冲区固定和等待事件，本实验衡量这些变化的合计效果。

原型两种窗口分别校验 412,562 和 411,316 帧。全部 36 轮主机与固件计数一致，无缺失、重复或板卡丢弃，各轮均读回原 CAN 配置并恢复使能状态。本次只实测一块板、三个 Bulk 端点，每条管道最多一笔在途。其他设备、Interrupt 端点和更高的队列深度仍需独立测量。

## 复测

在安装有 x64 .NET 11、MinGW-w64 和 libusb 1.0.30 的 Windows 主机上，从仓库根目录运行。补丁以 `9fb37c1` 为基线，只在实验检出目录应用。原始报告记录了生成测量二进制的源文件哈希，`ReplayPatchSha256` 对应仓库中的补丁。

```powershell
$patch = (Resolve-Path benchmarks/experiments/winusb-wait-set/prototype.patch).Path
$libusb = (Resolve-Path artifacts/libusb-1.0.30).Path
git worktree add --detach ../UsbSharp-waitset 9fb37c1
Push-Location ../UsbSharp-waitset
try {
    git apply --check $patch
    git apply $patch
    dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
    $app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
    $native = ./benchmarks/libusb-c/build.ps1 -LibUsbRoot $libusb
    foreach ($size in 14,7) {
        $env:USBSHARP_EXPERIMENT_WINDOW = "$size"
        dotnet $app usbsharp-workers 10
        dotnet $app usbsharp-events 10
        & $native 10 $size raw-off
    }
} finally {
    Remove-Item Env:USBSHARP_EXPERIMENT_WINDOW -ErrorAction SilentlyContinue
    Pop-Location
}
```

命令演示每种组合各运行一次。完整复测按原始记录中的 `Group` 与 `Order` 执行。实验程序集同时通过 Release x64 和 x86 各 266 项已有回归，硬件跑分均使用 x64。
