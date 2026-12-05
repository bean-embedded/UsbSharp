# 普通 IOCP 数组读写的单次提交检查

DM-USB2CANFD-S 深度 4 回环中，候选相对 #82 的热态托管分配六组都下降，每笔 USB 传输少 32.03 B（组内差值中位数）。全进程 CPU 在四组下降、两组上升，配对中位数节省 4.42 µs/笔。候选与同组 LibUsbDotNet 的 CPU 效率比中位数为 1.933 倍，六组均达到 1.5 倍，最低 1.568 倍。[原始记录](runs.jsonl) · [复算脚本](measure.py)

| 热窗中位数 | #82 IOCP | 单次检查 IOCP | LibUsbDotNet | 候选 − #82 的配对中位数 |
|---|---:|---:|---:|---:|
| 全进程 CPU（µs/笔 USB） | 24.514 | 21.887 | 45.711 | −4.423 |
| 托管分配（B/笔 USB） | 530.02 | 498.30 | 736.68 | −32.03 |
| 校验吞吐（帧/秒） | 6,906.4 | 6,907.1 | 6,899.0 | +6.67 |
| 读取 P99（ms） | 3.0282 | 3.0253 | 3.0367 | +0.0007 |
| 取消排空（ms） | 0.3750 | 0.3108 | 4,002.6695 | −0.0433 |

六个组内 CPU 差值为 −4.18、−4.67、+11.13、−5.24、−6.34、+2.58 µs/笔。样本支持分配收益，CPU 改善幅度还有较大波动。LibUsbDotNet 适配器在数据读取结束或超时后检查取消，本轮约 4 秒排空包含这段等待。

## 提交与生命周期

数组和数组切片的 `Pin` 由运行时执行。IOCP 在同一次设备锁内完成端点、接口代数和 RAW_IO 读取限制的检查，并将原生请求登记和投递。小型请求对象持有排空所需的设备、接口和管道。原生提交委托和提交时检查的令牌作为栈上的参数传递。自定义 `MemoryManager` 可执行应用代码，继续在锁外 Pin，再持锁复核。每笔传输都保留原生备用设置确认。此方案延长了单次持有设备锁的范围，六组数据覆盖单个提交循环，多提交线程的竞争仍待独立测量。[实现](../../../../src/UsbSharp/UsbSharp/UsbDevice.cs)

命名管道回归覆盖数组提交失败后的排空、数组切片短读、独立取消后其他数组请求继续完成或被关闭，以及自定义 Pin 期间切换接口设置。Release 构建 0 警告、0 错误，x64、x86 各通过 347/347。板上验证第三笔 IN 定向取消及其余读取按序交付。IOCP 数组读取在驱动超时 121 时保留经校验的 42 B 部分数据。[测试](../../../../tests/UsbSharp.Tests/DeviceLifetimeTests.cs)

## 采集与复算

使用 #82 归档中同一份基线 DLL（SHA-256 `073ba7f2589c5d00b984bb1af0264a20bca9c25622eff899a7d2ef9ab6226cc7`）。两份程序目录仅 `UsbSharp.dll` 不同。候选 DLL 的 SHA-256 为 `e52ca7ba2da5086c8a9c90f76b31c71d0d2639f2d06c7e8087ef4cff8a828e0f`。两份程序共用零自旋、`UsbSharp.WinUsb.UseThreadPoolIo=true` 的 runtimeconfig。Windows x64、.NET 11.0.0，固件 AUS 2.0.3，每帧 64 B，4 笔数据 IN、1 笔状态 IN、1 笔 OUT，使用 `Task.WhenAny`。每组按三种实现的一个排列启动，覆盖全部六种顺序。每个进程预热 2 秒、测量 8 秒。18 个热窗口完成 538,939 笔 USB 传输，含预热共校验 1,242,933 帧。每窗核对主机、板卡计数、丢失、重复及配置恢复。

从仓库根目录离线复算。复测时将 #82 归档对应的比较程序复制为两份，仅在候选目录替换 `UsbSharp.dll`。

```powershell
$study = 'benchmarks/experiments/public-pipe-iocp/array-submit'
python -B "$study/measure.py" "$study/runs.jsonl"
python -B "$study/measure.py" artifacts/array-repeat.jsonl --collect --baseline artifacts/iocp-compact/baseline --candidate artifacts/iocp-compact/candidate --native artifacts/libusb-c/libusb-1.0.dll
```

## 剩余分配

主测结束后，另对候选采集一次 12 秒的 `gc-verbose` EventPipe 跟踪。该窗口完成 45,074 笔传输，核验 83,236 帧。按现有解析器的窗口标记筛选，212 个分配采样估算中，`PortArrayRequest` 占分配字节的 38.2%，库创建的 `Task<int>` 占 17.5%，基准栈的 `CompleteOnInvokePromise` 和 `Task[]` 分别占 18.4% 和 14.6%。这些是采样占比。要进一步降低库内分配，可以优先比较复用请求状态与重新创建状态的成本，同时为每笔请求保留独立的 `Task<int>`，验证迟到的取消回调不会命中复用后的请求。[采样结果](allocation-profile.json)
