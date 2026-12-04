# 多端点会话的深度 4 真机对照

`MultiEndpointSession` 在 UsbSharp 程序集中提供内部实验入口。调用方为每条 Bulk 或 Interrupt 管道指定端点、每槽字节数和并发深度。每个槽持有固定缓冲区、完成事件和 `OVERLAPPED`。同一个消费者在各端点间投递和领取，等待时每个端点只关注最早提交的在途槽。CAN 组包、状态包解析、流控及帧校验都在基准程序中。[会话实现](../../../src/UsbSharp/UsbSharp/MultiEndpointSession.cs) · [板卡适配器](SessionAdapter.cs)

下面的 `input` 和 `output` 是从设备的活动接口枚举得到的端点。`GetSlot` 的第一个参数是配置数组中的端点下标，第二个参数是该端点的槽下标。调用方拥有会话，串行使用它，先关闭会话再关闭设备。原生传输在途时，缓冲区归该请求使用。取得结果并处理数据后才可再次提交。`CancelPending` 对每笔在途请求定向取消，`Dispose` 会等到原生终态才释放事件。等待循环可以传入独立的唤醒句柄来响应外部停止信号。

```csharp
using var session = new MultiEndpointSession(device, [new(input, 4096, 4), new(output, 512, 1)]);
var read = session.GetSlot(0, 0);
var write = session.GetSlot(1, 0);
read.Submit(read.Buffer.Length, cancellationToken);
request.CopyTo(write.Buffer.AsSpan());
write.Submit(request.Length, cancellationToken);
while (read.Pending || write.Pending)
{
    if (!session.Wait(100)) { cancellationToken.ThrowIfCancellationRequested(); continue; }
    if (write.IsCompleted && write.Result() != request.Length) throw new IOException("短写");
    if (read.IsCompleted) Consume(read.Buffer.AsSpan(0, read.Result()));
}
```

## 真机结果

| 深度 4，四个正式窗口中位数 | CPU µs/笔 USB | 托管 B/笔 USB | 帧/s | 接收 P99 ms | 取消排空 ms |
|---|---:|---:|---:|---:|---:|
| `master` 普通 `ReadAsync` / `WriteAsync` | 111.15 | 590.344 | 6,903 | 3.045 | 0.519 |
| 原单线程 WinUSB 原型 | 27.12 | 0.026 | 6,926 | 3.029 | 0.296 |
| 通用多端点会话 | 27.48 | 0.026 | 6,924 | 3.032 | 0.273 |
| 原生 C/libusb | 23.85 | — | 6,888 | 3.035 | 0.170 |

通用会话与原型的每笔 CPU 差值分别为 +9.99、+0.65、−3.26、−5.78 µs。四轮中各有两轮更高和更低，尚无法确认通用化带来固定 CPU 开销。与 C 比较，通用会话四轮都更高，组内差值中位数为 +3.68 µs/笔。与普通读写相比，通用会话的组内 CPU 降幅中位数为 75.7%。普通读写公开入口仍比 82.75 µs/笔的目标高 28.40 µs/笔。

| 深度 4，三轮诊断中位数 | 等待调用/万笔 | 有信号或回调的返回/万笔 | 完成数/次有效返回 | 协调线程上下文切换/万笔 |
|---|---:|---:|---:|---:|
| 原单线程 WinUSB 原型 | 9,711 | 9,710 | 1.030 | 9,462 |
| 通用多端点会话 | 9,713 | 9,713 | 1.030 | 9,485 |
| 原生 C/libusb | 9,829 | 9,829 | 1.017 | 9,646 |

本轮 C 的 CPU 较低，但每次有效返回交付的完成数较少，协调线程切换数略多。观察到的批量完成数和切换次数不足以解释 C 的 CPU 优势。两阶段含预热共验证 1,204,900 帧，50 个窗口的主机和板卡计数均一致、无丢失或重复，且已确认配置恢复。硬件覆盖三个 Bulk 端点，Interrupt 端点仍缺真机记录。

## 计量口径

Windows x64、.NET 11、DM-USB2CANFD-S（AUS 2.0.3）、libusb 1.0.30。数据 IN 深度 4，状态 IN 和数据 OUT 各一槽。CAN0 外部回环使用 64 B CAN FD 帧、5 Mbit/s 数据段、14 帧发送窗口、每个 OUT 最多 7 帧，RAW_IO 关闭。每个进程先运行 2 秒，在同一进程测量 5 秒。四种实现按四种顺序轮换，在每个位置各出现一次。

原型和通用会话使用同一个 C# 测量循环与库构建，通用会话直接交出自己的槽缓冲区，应用在其中组包和消费。普通读写从合并提交 `3cdcba1` 构建，用正式 `UsbDevice.ReadAsync` 和 `WriteAsync`。C 程序使用自己的 libusb 事件循环。每个窗口的 CPU µs/笔均由进程 CPU 时间除以该窗口已消费的数据 IN、状态 IN、数据 OUT 完成数得到。CPU 和托管分配包含组包、流控及校验。读 P99 从提交计到按序领取，排空从取消计到请求收尾。每个进程读回并恢复 CAN0 的配置与使能状态。[采集及复算](measure.py) · [逐窗记录和二进制哈希](runs.jsonl)

线程调度另采三轮。WinUSB 的等待次数是进入 `WaitHandle.WaitAny` 的次数，唤醒是返回信号的次数，收割数是信号返回后下一次循环内实际领取的完成数。C 的等待次数是调用 `libusb_handle_events_timeout_completed` 的次数，唤醒是至少交付一个完成回调的返回次数，收割数是相应回调数。这些应用层等待包括事件已就绪时的立即返回。线程上下文切换通过 Windows PDH 的 `Thread/Context Switches/sec` 原始累计值按当前线程 ID 在窗口边界取差，计入协调线程和采样边界的调度。普通异步入口由多个线程发布完成和续体，本轮的单线程切换指标覆盖原型、通用会话和 C 事件循环。[Windows 计数器采集](switches.c)

## 复测

在仓库根目录执行，准备 .NET 11 x64、Python 3、x64 MinGW-w64、官方 `artifacts/libusb-1.0.30` 和板卡。准备程序从 Git 重建历史测量循环，保留旧原型，并将本次会话源文件编入同一 UsbSharp 程序集。实验目录和新报告使用新路径。

```powershell
$study = 'benchmarks/experiments/multi-endpoint'
python "$study/prepare.py" artifacts/new-multi-endpoint
python "$study/measure.py" artifacts/new-multi-endpoint/result.jsonl --build artifacts/new-multi-endpoint
python "$study/measure.py" "$study/runs.jsonl"
```
