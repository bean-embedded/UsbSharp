# 普通 ReadAsync / WriteAsync 的线程池 I/O 完成验收

在 DM-USB2CANFD-S 的深度 4 持续回环中，普通管道 API 的 CPU 效率达到同负载 LibUsbDotNet 3.0.224 的 **2.177 倍**（12 个组内比值的中位数）。**11/12 组达到 1.5 倍**，第三小值 **1.6585** 高于预设门槛。正式验收按提交 `2aef89e` 中的计划一次性采集 12 对窗口。普通 `UsbDevice.Open` 在应用配置显式启用 `UsbSharp.WinUsb.UseThreadPoolIo` 时选择 Windows 线程池 I/O 完成方式。正式运行沿用逐笔活动备用设置校验。[采集前的计划](formal-plan.json) · [正式原始记录](acceptance.jsonl) · [公开 API 使用说明](../../../docs/公开API.md)

| 各自 12 个热窗口的中位数 | UsbSharp | LibUsbDotNet |
|---|---:|---:|
| 全进程 CPU（µs/笔 USB 传输） | 22.399 | 47.992 |
| 托管分配（B/笔 USB 传输） | 530.13 | 733.60 |
| 校验吞吐（CAN 帧/秒） | 6,911.69 | 6,905.34 |
| 读取 P99（ms） | 3.0231 | 3.0293 |
| 取消至排空（ms） | 0.3131 | 4,002.6335 |

每个组先分别计算 `1000 × 热窗全进程 CPU 毫秒 / 热窗内完成并领取的 USB 传输数`，再计算 `LibUsbDotNet / UsbSharp`。12 个效率比分别为 1.6157、2.1468、1.6585、2.7329、2.1881、1.4078、2.1659、2.2557、2.1203、2.8752、2.2664、2.6289。按预设规则，至少 10/12 组达到 1.5 倍才通过。按组计算的吞吐差中位数为 +8.38 帧/秒，读取 P99 差中位数为 −0.00375 ms。

Windows x64，.NET 11.0.0，固件 AUS 2.0.3（`386297c`）。双方使用相同的零自旋配置、`Task.WhenAny` 调用方、每帧 64 B 的 CAN FD 外部回环和 14 帧发送窗口。RAW_IO 关闭，数据 IN 有四笔 4 KiB 读取，状态 IN 和 OUT 各一笔。每个进程预热 2 秒、热测 8 秒。24 个热窗口共完成 **719,057 笔 USB 传输**。含预热共核验 **1,658,217 帧**，每个窗口都核对了主机和板卡计数并读回了恢复的 CAN0 配置。LibUsbDotNet 适配器在数据 IN 返回或超时后检查取消，约 4 秒的排空包含这段等待。

## 实现及生命周期

`BindIoCompletionCallback` 将设备文件与 Windows 线程池 I/O 完成端口关联。每笔请求登记独立的 `OVERLAPPED`，原生提交同步成功时也等其完成包。成功包提供实际字节数，库核查缓冲区长度、解除固定并退还设备在途计数。在请求锁之外发布 Task 结果，允许续体直接在 Windows 工作线程执行。失败包走现有 WinUSB 结果查询及取消映射。自定义 `MemoryManager` 的 `Unpin` 调度到托管线程池。事件池是 `Open` 的默认方式。[Windows 绑定接口](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-bindiocompletioncallback) · [请求实现](../../../src/UsbSharp/UsbSharp/Transfers/OverlappedRequest.cs)

真实命名管道回归覆盖缓冲区已有数据时的短读、一个调用方续体等待另一笔请求、只取消第三笔读取、带在途请求关闭，以及故障后的终态查询。x64 和 x86 各通过 344/344 个回归。板上四笔读取时，第三笔以其原令牌取消，其余三笔按序得到有效 `GET_VERSION` 应答。驱动超时用例保留 Win32 121 及已校验的 42 B 部分读取，并恢复超时和短包策略。[并发回归](../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs) · [板卡取消](../../../tests/UsbSharp.Tests/BoardLifetimeTests.cs) · [超时进度](../../../tests/UsbSharp.Tests/BoardTimeoutProgress.cs)

## 复测

在仓库根目录运行，下列第一条命令可以离线复算。重新采集时需要 .NET 11 x64、同一负载的板卡、原生 libusb 1.0.30 x64 和一个新的输出文件名。

```powershell
$study = 'benchmarks/experiments/public-pipe-iocp'
python -B "$study/formal.py" "$study/acceptance.jsonl"
dotnet build src/UsbSharp/UsbSharp.slnx -c Release -warnaserror
dotnet run --project tests/UsbSharp.Tests -c Release --no-build -- --usb2canfd-pipe-port-cancel
python -B "$study/formal.py" artifacts/public-acceptance-repeat.jsonl --collect --native artifacts/libusb-c/libusb-1.0.dll
```

## 探索记录

每轮覆盖三路的全部六种运行顺序。下表的效率比是各轮候选与同轮 LibUsbDotNet 的配对结果。正式验收独立使用上面的 12 组数据。

| 轮次 | 候选 | 效率比中位数 | 原始记录 |
|---|---|---:|---|
| 第一轮 | 设备完成端口线程取包后查询 WinUSB 终态 | 1.122 | [记录](runs.jsonl) |
| 第二轮 | 成功包提供长度，复用单备用设置确认 | 1.372 | [记录](fast.jsonl) |
| 第三轮 | 在第二轮方案上增加固定 OVERLAPPED 存储及溢出回退 | 1.228 | [记录](storage.jsonl) |
| 第四轮 | Windows 工作线程在锁外发布结果，复用单备用设置确认 | 2.566 | [记录](workers.jsonl) |

探索版本可在 `bc90f8e` 检查实现。`explore.py` 可直接离线复算各归档。每轮原始记录保留当时加载的 DLL 哈希。
