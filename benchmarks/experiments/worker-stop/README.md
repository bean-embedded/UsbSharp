# 同步工作线程停机测量

2026-12-03 在 Windows x64、.NET 11.0.0、DM-USB2CANFD-S（AUS 2.0.3）上测量定时发帧结束后的正常停机。构建提交为 `9737436`。普通异步模式和固定线程模式各启动三个 Release 进程，每个进程连续运行三轮，每轮重新打开会话、回环 5 秒、恢复原配置并关闭设备。两种模式按进程交错运行，使用相同的 64 B CAN FD 载荷、14 帧窗口、4096 B 单槽数据 IN 和关闭的 RAW_IO。[逐轮数据和构建标识](runs.jsonl)

下表单位为毫秒，按每个进程的首轮（每种模式 3 次）和第 2、3 轮（每种模式 6 次）分别取中位数。

| 模式 | 轮次 | 尾帧 | 最终板卡统计 | USB 排空 | 排空后至开始关闭 | 关闭设备 | 停机总耗时 |
|---|---|---:|---:|---:|---:|---:|---:|
| 固定线程 | 首轮 | 1.43 | 989.32 | 7.67 | 1315.94 | 6.08 | 2320.89 |
| 固定线程 | 后续 | 1.48 | 998.07 | 0.57 | 1303.20 | 0.19 | 2303.64 |
| 普通异步 | 首轮 | 2.09 | 991.44 | 4.98 | 1314.92 | 7.69 | 2320.34 |
| 普通异步 | 后续 | 1.61 | 998.15 | 0.36 | 1302.66 | 0.32 | 2303.10 |

`StopTimingMilliseconds.TailFrames` 从停止发包计至已发帧收齐、最后一笔 OUT 完成。`FinalBoardReport` 计至确认固件最终统计并进入取消流程。`DrainMilliseconds` 沿用原口径，从开始取消至收齐所有在途请求的结果。其中 `NotifyCancellation` 记录通知令牌的耗时，固定线程模式的 `AbortPipes` 包含中止调用及其排空等待，`CollectResults` 计至基准代码观察到所有结果。各时间点都取自主机的单调时钟。

固定线程模式三次首轮排空分别为 29.15、7.67、6.98 ms，后续六轮为 0.41～1.06 ms。`PostDrainCleanup` 包含指标整理、工作线程退出和配置恢复。恢复 CAN0 位定时时，基准会等待 1300 ms 让固件应用配置，然后读回核对。`DeviceClose` 单独记录设备关闭耗时，`Total` 计至设备关闭完成。逐轮校验了分段之和与总耗时，18 轮共验证 619,530 帧，主机和板卡计数均一致。

复测时从仓库根目录运行下列命令。最后一个参数控制同一进程内连续测量的轮数。

```powershell
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release
$app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
foreach ($pair in 1..3) {
    $modes = if ($pair % 2) { 'usbsharp-workers','usbsharp' } else { 'usbsharp','usbsharp-workers' }
    foreach ($mode in $modes) { dotnet $app $mode 5 3 }
}
```
