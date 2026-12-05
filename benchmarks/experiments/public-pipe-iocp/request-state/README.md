# IOCP 数组请求状态复用

USB2CANFD-S 的 CAN FD 深度 4 回环里，相对 #83 每笔 USB 传输少分配 170.38 B（六个组内差值的中位数）。六组均减少分配。全进程 CPU 的配对差值为 +0.46 µs/笔，三组更低、三组更高。[回环原始记录](loopback.jsonl)

| 六个热窗的中位数 | #83 | 复用版 | 配对差值（复用版 − #83） |
|---|---:|---:|---:|
| 托管分配（B/笔 USB） | 499.44 | 327.71 | −170.38 |
| 全进程 CPU（µs/笔 USB） | 24.79 | 23.21 | +0.46 |
| 校验吞吐（帧/秒） | 6,902.7 | 6,915.7 | +13.10 |
| 数据 IN 的 P99（ms） | 3.0227 | 3.0228 | −0.0031 |
| 取消至排空（ms） | 0.3435 | 0.3156 | −0.0323 |

双方使用 #83 的比较程序、相同的零自旋 runtimeconfig 和 `Task.WhenAny` 调用循环。A 使用 #83 归档的候选 DLL，B 只替换 `UsbSharp.dll`。每个进程预热 2 秒，热测 8 秒。12 个热窗共完成 359,555 笔 USB 传输，含预热共核验 829,284 帧。每窗核对主机及板卡计数、丢失、重复和 CAN0 配置恢复。此处使用 Windows x64、.NET 11.0.0 和 AUS 2.0.3 固件。

## 并发提交

在同一块板的命令接口上，1 个或 4 个专用线程向同一 IN 端点提交数组读取，总深度固定为 4。协调线程确认四笔读取都已提交，再逐条发送 `GET_VERSION` 并领取已完成的应答。最初试跑由四个线程同时发送命令，等待应答触发了期限取消。正式采集采用单个命令发送者。各窗口都校验了实际长度和完整应答内容。P99 从每次读取提交前计至协调线程领取并校验应答，包含命令排队时间。[逐窗记录](producers.jsonl) · [收发循环](producers/Program.cs)

| IN 提交线程数 | 指标 | #83 | 复用版 | 组内差值中位数 |
|---|---|---:|---:|---:|
| 1 | 托管分配（B/笔 USB） | 385.35 | 320.33 | −65.77 |
| 1 | 全进程 CPU（µs/笔 USB） | 37.19 | 37.43 | 0.00 |
| 1 | 查询/秒 | 12,536 | 12,826 | +262 |
| 1 | 领取应答 P99（µs） | 385.90 | 372.55 | −8.05 |
| 4 | 托管分配（B/笔 USB） | 392.39 | 327.09 | −65.30 |
| 4 | 全进程 CPU（µs/笔 USB） | 54.60 | 50.55 | −3.58 |
| 4 | 查询/秒 | 10,950 | 11,199 | +235 |
| 4 | 领取应答 P99（µs） | 495.25 | 470.55 | −20.85 |

两种线程数各六组，每组 A/B 顺序交错，1/4 线程的测量先后也交错。每个进程在同一次设备打开期间先执行 1,024 次预热查询，然后执行 16,384 次正式查询。共校验 417,792 个窗口内应答。四线程吞吐六组都提高，CPU 四组下降。CPU 和分配统计覆盖整个进程，包括提交线程、屏障、写入及应答验证。每笔完整查询计一笔 OUT 和一笔 IN。

## 生命周期

每个接口的每个方向和端点号最多保留一份空闲托管请求状态，并发超过一个时继续创建状态。每次提交得到独立的完成源和 `Task<int>`，并重新申请 `OVERLAPPED`、固定数组。成功完成包到达时，先解除固定、移出设备在途计数，再清除关联的取消令牌、查询和取消委托，归还状态。发布结果使用先前捕获的完成源。查询出错、需要定时重查或取消收尾的状态由 GC 回收。

定向取消注册持有本次完成源。工作项取得请求锁后核对当前完成源的引用。回归测试延迟一次真实令牌取消的工作项，等新请求复用同一份状态，再执行旧工作项，记录到的原生取消次数为零。随后执行新工作项，新的 Task 携自己的令牌取消，旧 Task 仍返回原短读长度。[竞态用例](../../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs)

Release 构建 0 警告、0 错误，x64、x86 各通过 348/348。板上另验了第三笔 IN 定向取消和其余三笔的后续交付，驱动报告超时 121 时保留经校验的 42 B 部分数据。性能测量范围为普通读写使用数组或数组切片的 IOCP 后端。

## 复算与采集

```powershell
$study = 'benchmarks/experiments/public-pipe-iocp/request-state'
python -B "$study/measure.py" "$study/loopback.jsonl"
python -B "$study/producers.py" "$study/producers.jsonl"
```

回环重测使用 #83 归档对应的比较程序目录及其副本，仅在副本替换候选 `UsbSharp.dll`。为并发提交测量构建 `producers/Producers.csproj` 的 Release 输出，复制为两个目录并分别放入与回环一致的 A/B 库。主机设置位于该项目生成的 runtimeconfig 中。以下采集命令以新的目标文件保存原始记录。

```powershell
python -B "$study/measure.py" artifacts/repeat-loopback.jsonl --baseline artifacts/iocp-compact/candidate --candidate artifacts/port-state/new --native artifacts/libusb-c/libusb-1.0.dll
python -B "$study/producers.py" artifacts/repeat-producers.jsonl --baseline artifacts/port-state/producer-A --candidate artifacts/port-state/producer-B
```
