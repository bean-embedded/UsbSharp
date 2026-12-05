# 单备用设置接口的逐笔原生查询成本

DM-USB2CANFD-S 上，按接口和代数复用首次原生确认后，两个计数热窗口的 `WinUsb_GetCurrentAlternateSetting` 调用都降为零。另采六组关闭计数器的 CPU 配对，普通 `ReadAsync` / `WriteAsync` 的全进程 CPU 节省量中位数为 **1.61 µs/笔**。六组中四组节省，两组增加，范围为 **−4.70 至 +15.79 µs/笔**。本批将复用保留为内部实验选项。[逐窗原始记录](runs.jsonl) · [采集与复算脚本](measure_alt.py)

## 描述符及查询次数

每次打开设备都用 `GET_CONFIGURATION` 取得活动配置值，再按值读取完整配置描述符。本次返回配置 `1`，总长度 78 字节。原始描述符随每个窗口归档。按 `bInterfaceNumber` 分组得到下表。

| 接口 | 声明的 `bAlternateSetting` 值 | 端点 | 本次用途 |
|---:|---:|---|---|
| 0 | 仅 `0` | `0x83`、`0x03` | `0x83` 状态 IN |
| 1 | 仅 `0` | `0x82`、`0x02` | 窗口外的命令与应答 |
| 2 | 仅 `0` | `0x81`、`0x01` | 四笔数据 IN、一笔数据 OUT |

A 逐笔查询。B 仅在端点所属接口声明单一设置、该值与端点快照相符且本代原生查询成功后复用。同一接口的 IN 和 OUT 共用确认。每次设置切换都会推进接口代数，即便切回原设置，新代首次读写仍需原生确认。描述符没有覆盖的接口和多设置接口逐笔查询。实验选择只作用于普通异步管道读写。[校验及原生提交](../../../src/UsbSharp/UsbSharp/UsbDevice.cs) · [接口状态](../../../src/UsbSharp/UsbSharp/UsbDevice.AlternateSettings.cs)

| 独立计数热窗 | A 原生查询 / USB 完成 | B 原生查询 / USB 完成 |
|---|---:|---:|
| A 先跑 | 29,799 / 29,798 | 0 / 29,902 |
| B 先跑 | 29,900 / 29,900 | 0 / 29,918 |

B 在每个热窗前共查询 3 次，覆盖状态、命令和数据三个接口。原生查询按提交时刻计数，传输按领取完成时刻计数，窗口边界允许两者相差一笔。

## 六组全进程 CPU 配对

两组路径共用 Release DLL `14a45ec516f6467ef669dc2ccbd8b334371396bc34afd651f402bc163838d2d2`、正式读写和 `Task.WhenAny` 调用方。每个进程读回实际 `_maxSpinCount=0`，先预热 2 秒，再测 8 秒。每种运行顺序各三组。CPU 为窗口内全进程处理器时间除以实际完成的 USB 传输笔数。前两列分别取热窗中位数，末列先在同一组内相减，再取中位数。

| 热窗口指标 | A 逐笔查询 | B 按代复用 | 配对 A − B |
|---|---:|---:|---:|
| CPU（µs/笔） | 49.573 | 46.492 | **+1.612** |
| 校验吞吐（帧/s） | 6,907.9 | 6,906.7 | −1.1 |
| 读取 P99（ms） | 3.0262 | 3.0290 | +0.0045 |
| 取消至排空（ms） | 0.3933 | 0.4068 | −0.0038 |

按采集顺序，六组 CPU 节省量为 **−4.70、+1.61、−0.16、+8.39、+15.79、+1.62 µs/笔**。十二个 CPU 热窗口共完成 359,365 笔传输。所有轮次含预热共核验 1,104,767 帧，主机与板卡计数一致，逐窗读回并恢复 CAN0 配置。

复算 #71 得到两个零自旋热窗口中该调用栈分别占 7.50、6.20 µs/笔，当时相距 LibUsbDotNet 1.5 倍效率目标的配对中位数为 16.49 µs/笔。本次测得的是省去查询后的端到端 CPU 变化。六组差值跨过零，尚无法确认稳定节省 6～8 µs/笔。1.5 倍效率仍需同轮 LibUsbDotNet 数据验收。[#71 性能记录与采样归档](../threadpool-spin/README.md)

## 生命周期与复测

回归在缓存已命中时，让自定义 `Pin()` 将设置从 `7` 切到 `1` 再切回 `7`。旧端点被拒绝，原生提交次数为零，缓冲区恰好 `Unpin` 一次，重新取得端点后下一笔重新查询。另测了失败或值不一致后的重查、同接口 IN/OUT 共享首次确认，以及多设置或未知接口在第二笔仍然检查原生值。[生命周期测试](../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs)

在仓库根目录运行。离线复算只需 Python。重新采集需要一块空闲板卡和新的输出文件路径。

```powershell
$study = 'benchmarks/experiments/alternate-query'
python -B "$study/measure_alt.py" "$study/runs.jsonl"
dotnet build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release -warnaserror
python -B "$study/measure_alt.py" artifacts/new-alternate-query.jsonl --collect
```
