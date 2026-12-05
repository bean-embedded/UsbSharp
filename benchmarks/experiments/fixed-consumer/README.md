# 固定消费者线程的三路真机对照

固定消费者比 #76 异步消费者在六组中均节省了全进程 CPU，配对中位数为 **20.98 µs/笔**，范围为 **14.28～29.09 µs/笔**。同组 `LibUsbDotNet CPU / 固定消费者 CPU` 的中位数为 **1.322 倍**，六组中一组达到 1.5 倍。按每组 `固定消费者 CPU − LibUsbDotNet CPU / 1.5` 计算，距目标还差 **4.00 µs/笔**（配对中位数）。#77 的 27.40 µs/笔来自另一时段。

| 主测热窗口的中位数 | CPU（µs/笔） | 校验吞吐（帧/s） | 读取 P99（ms） | 取消排空（ms） | 托管分配（B/笔） |
|---|---:|---:|---:|---:|---:|
| B　#76 异步消费者 | 58.26 | 6,903 | 3.032 | 0.476 | 0.019 |
| F　固定消费者 | 35.59 | 6,922 | 3.029 | 0.482 | 0.021 |
| D　LibUsbDotNet | 45.70 | 6,896 | 3.032 | 4,002.193 | 733.430 |

| 运行顺序 | B − F，节省 CPU（µs/笔） | D / F，CPU 效率比 | F − D/1.5，距目标（µs/笔） |
|---|---:|---:|---:|
| BFD | 20.95 | 1.574 | −1.48 |
| FDB | 29.09 | 1.361 | +3.28 |
| DBF | 14.28 | 1.351 | +3.56 |
| DFB | 28.06 | 1.294 | +4.44 |
| FBD | 14.76 | 1.052 | +12.45 |
| BDF | 21.01 | 1.110 | +10.14 |
| **配对中位数** | **20.98** | **1.322** | **+4.00** |

按组计算 F 减 B 再取中位数，校验吞吐增加 20.12 帧/s，读取 P99 缩短 2.3 µs，取消排空缩短 0.029 ms。主测 18 个热窗完成 **539,136 笔 USB 传输**。包含预热及诊断共 40 个窗口，主机和板卡计数一致，共校验 **1,380,082 帧**。

两个独立诊断热窗口的原生 TID 分别为 **19324** 和 **25576**，逐轮核对分别为 **42,013 次**和 **29,738 次**，各窗始终由其启动时的独立线程消费。

## 消费循环和取消

B 使用 #76 的槽位凭据，由异步消费者等待扫描通知。F 使用同一套原生请求、所有者线程、提交队列、固定缓冲区及槽位凭据。每个 F 窗口在默认调度器上启动一个 `LongRunning` 任务，消费循环在独立线程上通过 `AutoResetEvent.WaitOne` 等待。所有者每轮扫描完已就绪的请求后调用 `Set`。消费者依次检查队首数据 IN、状态 IN 和 OUT，尚有可按序处理的结果时继续收割。合并的通知只负责唤醒，实际完成状态保存在各槽中。D 运行 LibUsbDotNet 3.0.224 和 libusb 1.0.30。[等待实现](../../UsbSharp.Benchmarks/FixedConsumerSignal.cs) · [共享收发循环](../../UsbSharp.Benchmarks/CanLoopbackStream.cs)

消费循环为外部取消注册一次唤醒回调，热态的每次等待使用 `CancellationToken.None`。窗口及尾部期限通过定时任务唤醒同一个事件。板卡统计有独立的超时令牌。所有者先排空原生请求，关闭时同步处理可能迟到的定时回调。[生命周期回归](../../../tests/UsbSharp.Tests/MultiEndpointTests.cs)

## 测量与复算

DM-USB2CANFD-S 的 CAN0 使用外部回环。数据 IN 深度为 4，每笔 4 KiB，另有一笔状态 IN 和一笔最多七帧的 OUT。主测六组覆盖三条路径全部六种启动顺序，每条路径在每个启动位置出现两次。每个独立进程预热 2 秒，再测 8 秒。采集脚本校验实际自旋为 0、加载的 DLL、固件及通道配置、帧序号与载荷、板卡计数以及每窗结束时的配置恢复读回。全进程 CPU 时间除以实际完成的数据 IN、状态 IN 和 OUT 笔数，得到 CPU µs/笔。吞吐以 CAN 帧计，读取 P99 从提交计到按序领取，取消排空从发出取消计到全部已接纳请求结束。LibUsbDotNet 适配器在数据 IN 返回或超时后检查取消。[逐窗记录](runs.jsonl) · [#77 验收口径](../session-task-delivery/slot-receipt/README.md)

主测结束后另开两个固定消费者诊断进程。探针记录独立线程启动时的原生 TID，在消费循环开始、每一轮循环顶部与退出时调用 `GetCurrentThreadId` 核对。主测关闭该探针。

在仓库根目录执行第一条 Python 命令可离线复算。重新上板采集需要指定新的输出文件。

```powershell
$study = 'benchmarks/experiments/fixed-consumer'
python -B "$study/study.py" "$study/runs.jsonl"
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
python -B "$study/study.py" artifacts/new-fixed-consumer.jsonl --collect
```

后续在相同负载上测量了[复用 WaitAny 命中槽的全进程 CPU 和实际检查次数](wait-hit/README.md)。

[四路下标直取实验](indexed-hit/README.md)比较了提前保存命中快照和返回后反查的净 CPU 成本。后续基线沿用 #79。
