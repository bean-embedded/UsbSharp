# 异步读取槽复用对照

2026-12-03 在 DM-USB2CANFD-S（AUS 2.0.3）上比较同一份 Release x64 程序的两种运行方式。原型为每个 IN 端点缓存一对手动复位事件和原生 `OVERLAPPED`。每次投递前重置事件、清零原生结构。每笔读取仍独立固定缓冲区、注册等待并等待原生终态。该原型用于单设备测量进程，基准在端点请求排空后释放缓存。

采用 CAN0 外部回环，64 B CAN FD 载荷，14 帧窗口，`raw-off`，IN 块 4096 B，深度 1。每轮发帧 10 秒。每种模式各跑六轮，第一对用于预热。此后交替先后顺序，各取五轮的中位数。每个运行独立打开设备并恢复 CAN0 配置。

| 每轮指标 | 逐请求创建 | 复用读取槽 |
|---|---:|---:|
| 每千笔窗口内完成的 USB 传输所分摊的进程托管分配（B） | 1,617,127 | 1,581,196 |
| 进程 CPU 时间（ms） | 5,203.1 | 6,406.3 |
| 有效吞吐（帧/秒） | 6,874.7 | 6,881.7 |
| RX 延迟 P99（ms） | 0.8683 | 0.8827 |
| 取消到排空（ms） | 9.0648 | 9.0081 |

两组正式运行分别校验 343,990 和 343,923 帧，主机和板卡的计数逐轮一致。分配指标采用每轮 `1000 × ProcessAllocatedBytes / WindowTransfers`，其中分子含 CAN 协议、三个端点的 I/O 和测量循环，分母包含数据 IN、状态 IN 和 OUT 完成。板卡负载下分配下降约 2.2%，吞吐变化约 +0.1%，CPU 时间中位数增加约 23%。本轮保留现有生产实现。IOCP 是独立完成机制，本次数据只覆盖事件后端。[逐轮原始指标](runs.jsonl)

复测时从已提交的基准版本创建独立工作目录，再对该目录应用原型并构建。命令从本仓库根目录执行。

```powershell
$prototype = (Resolve-Path benchmarks/experiments/read-slots/prototype.patch).Path
git worktree add --detach ../UsbSharp-read-slots db9ee51
git -C ../UsbSharp-read-slots apply $prototype
dotnet build ../UsbSharp-read-slots/benchmarks/UsbSharp.Benchmarks -c Release
$bench = '../UsbSharp-read-slots/benchmarks/UsbSharp.Benchmarks/bin/Release/net11.0-windows/UsbSharp.Benchmarks.dll'
try {
    foreach ($pair in 0..5) {
        $order = if ($pair % 2 -eq 0) { '0','1' } else { '1','0' }
        foreach ($mode in $order) {
            $env:USBSHARP_REUSE_READ_SLOTS = $mode
            dotnet $bench usb2canfd-loopback 10 14 raw-off
            if ($LASTEXITCODE -ne 0) { throw "第 $pair 对测量失败，读取槽模式 $mode" }
        }
    }
} finally { Remove-Item Env:USBSHARP_REUSE_READ_SLOTS -ErrorAction SilentlyContinue }
```
