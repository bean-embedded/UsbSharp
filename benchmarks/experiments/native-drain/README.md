# 原生取消到调用方排空的时间点

在 DM-USB2CANFD-S（AUS 2.0.3）上，每种完成方式启动三个新的 .NET 11 x64 进程。每个进程连续运行三轮，每轮重开会话，在 RAW_IO 关闭、14 帧窗口下回环 5 秒，再取消数据 IN 与状态 IN。普通异步和单线程模式使用原 wait-set 实验的基线，固定线程使用合入漏中止修复的 `f2a0f66`。两个基线的时间点定义相同。共 27 轮，校验 923,560 帧，各轮主机与固件计数一致且恢复原配置。[原始记录](runs.jsonl)

各列是从发出停止取消请求起经过的毫秒数。每轮取两个在途端点中最早一次进入原生取消，以及最晚一次返回取消、观察到原生终态和发布结果的时刻，再按运行组取中位数。

| 实现 | 轮次 | 首次进入原生取消 | 最后一次取消返回 | 观察到最后一个终态 | 最后一个结果已发布 | 调用方排空完成 |
|---|---|---:|---:|---:|---:|---:|
| 普通异步 | 首轮（3） | 1.671 | 2.152 | 2.239 | 5.021 | 5.692 |
| 普通异步 | 后续（6） | 0.071 | 0.156 | 0.245 | 0.292 | 0.375 |
| 固定线程 | 首轮（3） | 4.510 | 5.004 | 4.995 | 5.144 | 8.826 |
| 固定线程 | 后续（6） | 0.144 | 0.330 | 0.316 | 0.380 | 0.433 |
| 单线程原型 | 首轮（3） | 1.231 | 1.647 | 6.867 | 6.909 | 7.062 |
| 单线程原型 | 后续（6） | 0.012 | 0.106 | 0.286 | 0.297 | 0.304 |

普通异步的每轮两个请求中，较慢的取消回调从进入回调到进入 `CancelIoEx`，首轮中位数为 0.521 ms，后续轮次为 0.015 ms。单线程原型首轮主要间隔出现在 `CancelIoEx` 返回到循环查询到终态之间。这个间隔包含循环开始消费结果的时间。固定线程并发观察终态，读取线程可在执行 `WinUsb_AbortPipe` 的线程返回前得到终态。数据反映每个进程首次和后续停机的差异，未分别测量 JIT、调度和驱动内部耗时。

`Trace.Start` 在 `CancelAsync` 前取样，`End` 在消费完全部在途结果后取样。`Trace.Pipes` 按端点关联请求，每行 `Ticks` 依次保存令牌回调入口、原生取消调用前、该调用返回后、查询确认原生终态、托管结果发布后的单调时间戳。回调字段为 0 表示该实现直接中止。普通异步在设置原任务结果后取样，固定线程在置位 `_done` 后取样，单线程原型在收尾适配器得到已完成的取消任务后取样。固定线程使用 `WinUsb_AbortPipe`，另外两种模式使用 `CancelIoEx`。毫秒换算为 `1000 × (tick - Start) / Frequency`。运行记录以 `Start` / `Completed` 区分两个独立构建。

## 复测

以下命令从仓库根目录运行。诊断代码仅参与指定检出的实验构建。原生时间点直接取自 Windows 调用的用户态边界，测量包含诊断开销。

```powershell
$probe = (Resolve-Path benchmarks/experiments/native-drain).Path
$waitSet = (Resolve-Path benchmarks/experiments/winusb-wait-set/prototype.patch).Path
$dest = 'src/UsbSharp/UsbSharp/Transfers/DrainProbe.cs'
git worktree add --detach ../UsbSharp-trace-events 9fb37c1
git -C ../UsbSharp-trace-events apply $waitSet
git -C ../UsbSharp-trace-events apply "$probe/async-events.patch"
Copy-Item "$probe/DrainProbe.cs" "../UsbSharp-trace-events/$dest"
git worktree add --detach ../UsbSharp-trace-workers f2a0f66
git -C ../UsbSharp-trace-workers apply "$probe/workers.patch"
Copy-Item "$probe/DrainProbe.cs" "../UsbSharp-trace-workers/$dest"
$app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
foreach ($tree in '../UsbSharp-trace-events','../UsbSharp-trace-workers') {
    dotnet build "$tree/benchmarks/UsbSharp.LibUsbDotNetComparison" -c Release
}
$env:USBSHARP_EXPERIMENT_WINDOW = '14'
foreach ($i in 1..3) {
    $modes = if ($i % 2) { 'usbsharp','usbsharp-events' } else { 'usbsharp-events','usbsharp' }
    foreach ($mode in $modes) { dotnet "../UsbSharp-trace-events/$app" $mode 5 }
}
foreach ($i in 1..3) { dotnet "../UsbSharp-trace-workers/$app" usbsharp-workers 5 3 }
```

`async-events.patch` 在每次调用中运行三轮，保留原实验的 `usbsharp-events` 入口。独立于板卡测量，主线测试 `DeviceLifetimeTests` 用 Windows 命名管道覆盖池化事件的立即完成、挂起、复用后收到迟到通知、单笔取消及带在途读取的关闭。
