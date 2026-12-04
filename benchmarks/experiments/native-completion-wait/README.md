# 普通异步管道请求集中等待原生完成事件

**设备级集中等待的 CPU 节省量中位数为 0.35 µs/笔。** 三组节省、三组增加。实验组相对同轮 LibUsbDotNet 的 CPU 效率比中位数为 0.967 倍，六组均低于 1.5 倍。本轮 LibUsbDotNet 的 CPU 中位数为 113.98 µs/笔，对应 1.5 倍门槛为 75.99 µs/笔。

| 实现，各热窗口的中位数 | CPU µs/笔 USB | 帧/s | 读 P99 ms | 取消排空 ms | 六个热窗口的通过帧数 |
|---|---:|---:|---:|---:|---:|
| UsbSharp 事件池 | 112.45 | 6,898.7 | 3.186 | 0.526 | 331,319 |
| UsbSharp 设备线程 | 113.62 | 6,879.5 | 3.302 | 0.416 | 330,471 |
| LibUsbDotNet | 113.98 | 6,883.3 | 3.135 | 4,032.9 | 330,422 |

下表先按同一组计算 CPU 节省量及效率比，再取组间中位数。P、T、L 分别为事件池、设备线程、LibUsbDotNet。

| CPU 节省 µs/笔（P−T） | 组 | 顺序 | P CPU | T CPU | L CPU | 同轮目标 L/1.5 | 效率比 L/T |
|---:|---:|---|---:|---:|---:|---:|---:|
| -6.07 | 1 | PTL | 111.85 | 117.92 | 116.58 | 77.72 | 0.989 |
| +10.00 | 2 | TLP | 132.51 | 122.50 | 115.85 | 77.23 | 0.946 |
| -1.72 | 3 | LPT | 113.04 | 114.76 | 105.42 | 70.28 | 0.919 |
| +4.06 | 4 | LTP | 116.55 | 112.49 | 112.12 | 74.75 | 0.997 |
| +2.41 | 5 | TPL | 105.10 | 102.69 | 96.71 | 64.47 | 0.942 |
| -3.13 | 6 | PLT | 105.45 | 108.58 | 118.71 | 79.14 | 1.093 |

共 36 个冷、热窗口，核验 1,239,310 帧。每轮发送、逐帧校验及板卡计数一致，未见丢失、重复或发送错误，各轮均读回配置并恢复使能状态。

三种实现共用普通 `ReadAsync` / `WriteAsync` 与 `Task.WhenAny` 调用循环。基线通过事件池在线程池上注册等待。实验组由每个设备的一个后台线程执行 `WaitHandle.WaitAny`。收到一个信号后，线程先处理该请求，再非阻塞地检查其余事件。两种 UsbSharp 路径进入同一个 `OverlappedRequest.OnSignal`，共用提交、缓冲区固定、定向取消、终态查询和 `Task<int>` 发布代码。第三组使用 LibUsbDotNet 3.0.224 与原生 libusb 1.0.30。[集中等待线程](../../../src/UsbSharp/UsbSharp/Transfers/DeviceCompletionWait.cs) · [请求完成路径](../../../src/UsbSharp/UsbSharp/Transfers/OverlappedRequest.Events.cs)

槽加入或退出时，通过一个控制事件通知线程更换等待集合。移除的句柄在旧的等待和扫描结束后释放。现有池最多保存四个空闲槽。实验线程的一个等待集合支持最多 63 个管道事件。本轮正常负载为四笔数据 IN、一笔状态 IN 和一笔 OUT。

上板测量前，在 DM-USB2CANFD-S 的空闲 `0x82` 端点挂起四笔真实读取。只取消第三笔，该任务以原令牌完成且缓冲区解除固定，另三笔仍在途。随后发出三个 `GET_VERSION`，第 1、2、4 笔均按序取得正确应答并解除固定。Windows 命名管道回归还核对了这四笔的结果查询来自同一个设备等待线程。[板卡用例](../../../tests/UsbSharp.Tests/BoardLifetimeTests.cs) · [无硬件回归](../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs)

Windows x64、.NET 11、AUS 2.0.3 板卡。CAN0 外部回环使用 64 B CAN FD 帧、5 Mbit/s 数据段、14 帧发送窗口、每个 OUT 最多 7 帧、数据 IN 缓冲区 4096 B，关闭 RAW_IO。三种实现的六种排列各运行一次。每个组合使用独立进程，先预热 2 秒，再测量 8 秒。主指标为同组的基线 CPU 减实验组 CPU，单位为 µs/笔 USB 传输，每轮先按进程 CPU 时间除以该发送窗口内实际完成的传输笔数，再配对。效率使用同轮 LibUsbDotNet 与实验组的 CPU µs/笔之比。读取 P99 包含提交至按序消费的排队时间。排空从取消开始计时，LibUsbDotNet 适配器在底层读取返回后检查取消，数据 IN 超时配置为 5 秒。[逐窗记录与构建哈希](runs.jsonl) · [采集与复算](study.py)

```powershell
# 在仓库根目录运行
$study = 'benchmarks/experiments/native-completion-wait'
python -B "$study/study.py" "$study/runs.jsonl"
dotnet run -c Release --project tests/UsbSharp.Tests -- --usb2canfd-device-wait-cancel
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
$app = 'benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
python -B "$study/study.py" artifacts/device-completion-repeat.jsonl --app $app --native artifacts/libusb-c/libusb-1.0.dll
```
