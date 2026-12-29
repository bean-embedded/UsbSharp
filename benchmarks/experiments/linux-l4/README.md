# Linux L4.1 三路基线与 L4.2 端点校验

后续实验见[提交通知与请求存储的四路对照](queue.md)。下文 A、B、C 是原生与托管基线的代号，后续实验单独比较四个 UsbSharp 构建。

[直接提交 URB 与分线程计时](direct.md) 对比 #92 原 DLL、默认队列和实验路径，附普通预热及长预热结果。

[直接提交与固定消费者](fixed.md) 在同一份 DLL 上比较普通 await、固定线程阻塞等待和单消费者合并通知。

[固定消费者与可复用结果凭据](receipt.md) 对比每笔 Task 和按代数领取的结果，单独记录取消到终态、领取异常并核对令牌两个时间点。

[单线程提交、收割和消费](owner.md) 在同一台机器上对比原生 C/usbfs、C/libusb、两条双线程路径和单线程凭据原型，附线程身份和取消记录。

在 Ubuntu 22.04.5 x64 原生直连的 DM-USB2CANFD-D 上，三路双通道回环吞吐接近。普通 UsbSharp API 相对直接 C/usbfs 每笔多用 40.02 µs 全进程 CPU，六组方向一致。短查询每笔多用 21.28 µs。去掉端点校验的捕获谓词后，两种负载的 12 组配对均减少了托管分配。CPU 差值仍有反向样本。

## 1. 测量范围

- i3-12100F，Linux 6.8.0-163-generic，glibc 2.35，GCC 11.4.0 -O2，.NET SDK 11.0.100 / Runtime 11.0.0。D 型 34b7:6632，AUD 2.0.1，USB 480 Mbit/s。编译与测量都在 Ubuntu 机上完成。
- A 为 [C/usbfs](native.c)，B 用同一份 C 循环和系统 libusb 1.0.25 的异步 API，C 为 [UsbSharp 0.2.0-preview.1](Program.cs) 的公开 ReadAsync / WriteAsync。A、B 由一个调用线程提交和处理完成。C 使用库的 usbfs 所有者线程、异步续体和普通 Task，CAN 以 Task.WhenAny 等待。只在基准进程配置零自旋，不修改库或系统默认值。原生参照的线程模型与 C# 调用方有区别，差值包含完成交付和调用循环。
- [三路逐窗记录](baseline.jsonl) 按 ABC、BCA、CAB、CBA、ACB、BAC 交错，每路径每个位置两次。每个进程先预热再测一次。使用本地 L3 包，通用 DLL SHA-256 为 `3cc7de43a39df13b995042e69c922c4046d3b41edccba812dc7902f15b8a7e1f`。
- 进程 CPU 用 CLOCK_PROCESS_CPUTIME_ID，分母是窗口内交付的成功 USB 数据 IN、OUT 和状态 IN 完成数之和。速率使用窗口墙钟时间，MiB/s 计入上述端点实际收发字节。分配用 GC.GetTotalAllocatedBytes(true) 的进程差值，含调用方。C 程序未测原生分配。线程数是窗口后 /proc 快照，包含运行时线程。表格每格取六个热窗口中位数，文中的差值和比例先在组内计算。
- 排空在窗口外独立测量。各路先清理窗口残留请求，再发 1 或 4 笔静默 IN，等 10 ms 后从请求取消计时至全部取得取消终态。C# 逐笔检查原令牌。该数字不包含整个会话关闭。另挂一笔静默 IN，静置 800 ms 后测 500 ms 全进程 CPU，按单核百分比列出，包含运行时后台工作。试跑发现短空闲窗口易受 .NET 启动开销影响，不能将全部空闲 CPU 归于 usbfs。

## 2. 基线

**深度 1，GET_VERSION。** 一次查询先投 512 B IN，再写 7 B OUT，收到 42 B 应答。首笔检查封装、ACK、CRC、型号和版本，后续逐字节比对。P99 从发起 IN 到取得两笔结果。预热 8,192 次，计时 24,576 次。18 个热窗口共 884,736 笔 USB 传输，含预热核验 589,824 个应答。

| 路径 | CPU µs/笔 | 查询/s | P99 µs | 排空 µs | MiB/s | 线程 | 空闲 CPU | B/笔 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| A · C/usbfs | 15.34 | 9,264 | 127.86 | 78.80 | 0.433 | 1 | 0.008% | — |
| B · C/libusb | 18.61 | 8,281 | 129.79 | 86.46 | 0.387 | 2 | 0.010% | — |
| C · UsbSharp | 36.22 | 8,069 | 136.68 | 222.03 | 0.377 | 13 | 0.404% | 312.03 |

**深度 4，物理 CAN0 → CAN1。** 两路均为正常收发，仲裁段 1 Mbit/s，数据段 5 Mbit/s，标准 ID 0x123，FD+BRS，64 B 载荷。四笔 4096 B 数据 IN、一笔 512 B 状态 IN、最多一笔数据 OUT。每批 7 帧，在途窗口上限 14 帧，以已验证的接收进度控制发送。预热 7,000 帧，计时 28,000 帧。P99 只统计非空数据 IN，从提交至按提交顺序领取。18 个热窗口共 243,500 笔 USB 传输，含预热校验 630,000 帧。

| 路径 | CPU µs/笔 | 帧/s | 读 P99 ms | 排空 ms | MiB/s | 线程 | 空闲 CPU | B/笔 |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| A · C/usbfs | 19.55 | 6,985 | 2.999 | 0.357 | 1.033 | 1 | 0.007% | — |
| B · C/libusb | 21.29 | 6,991 | 2.998 | 0.360 | 1.034 | 2 | 0.008% | — |
| C · UsbSharp | 59.56 | 6,987 | 3.000 | 0.862 | 1.034 | 14 | 0.414% | 511.05 |

[板卡控制程序](board.py) 在计时进程外使用系统 libusb 读取双通道统计、临时设置位定时、检查使能和恢复。C/usbfs 和 UsbSharp 进程都直接访问内核。按通道、ID、标志、会话标识、序号和数据逐帧校验，拒绝串入、缺失、重复、回显和短写。冷热窗口使用不同标识。每进程和每组分别对账 CAN0 接纳及完成、CAN1 收到的帧数和两边的丢弃及失败计数，按无符号 32 位差值处理回绕。

## 3. 端点身份校验优化

[配对逐窗记录](endpoint.jsonl) 的 X 是同目录重建的 a7aaa00，Y 仅将 Linux 校验中的捕获谓词 Any 改成按索引循环，仍然比较引用身份。拒绝字段相同的复制描述符和旧接口快照。两侧复用同一个调用方和运行时配置，测量顺序为 XY、YX、YX、XY、XY、YX。查询预热 4,096 次，热窗 16,384 次。回环预热 3,500 帧，热窗 14,000 帧。窗口较三路基线短，只在本轮配对内判断变化。

| 负载 | X → Y 分配 B/笔 | 配对节省 B/笔 | CPU 节省 µs/笔 | 吞吐变化 | P99 变化 µs | 排空变化 µs |
|---|---:|---:|---:|---:|---:|---:|
| GET_VERSION | 320.65 → 248.24 | 72.40 | 2.32 | +0.89% | +0.23 | +70.71 |
| CAN0 → CAN1 | 525.62 → 442.54 | 83.98 | 4.46 | −0.06% | +0.52 | +17.81 |

短查询分配节省 69.00 至 96.96 B/笔，CAN 回环节省 71.37 至 97.57 B/笔。CPU 分别在 4/6 和 5/6 组减少。短查询排空有 4/6 组延长，最大延长 870.16 µs，回环有 3/6 组延长。不能承诺 CPU 或排空收益。热窗口计 393,216 和 81,181 笔 USB，含预热核验 245,760 个应答和 210,000 帧。两项正式实验合计 **835,584 个应答、840,000 帧**，预跑和单独诊断不计入。

## 4. 独立诊断

[strace 5.16 统计](trace.jsonl) 使用 [trace.py](trace.py) 采集，每路一个进程，2,048 个查询及 3 笔静默读取。三路各提交 4,099 次、撤销 3 次。A、B、Y 的 REAPURBNDELAY 调用为 8,193、8,149、9,386 次，包含 EAGAIN。Y 有 4,103 次 eventfd 写入和 2,067 次读取，进程内 futex 调用 16,531 次。跟踪会改变调度，全进程调用次数不能换算为节省的 CPU。下一项可以单独测试合并普通入队通知，保留取消、关闭、切换和断连的独立唤醒与排空回归。

## 5. 复算与复测

离线核对本批归档，使用 Python 3.10 或更高版本，无需设备或 libusb。

```bash
cd benchmarks/experiments/linux-l4
python3 -B report.py
python3 -BO test_report.py
```

硬件复测只适用于专用 D 型板，CAN0 与 CAN1 仅相互接线且与其他总线隔离。脚本会向物理总线发帧，要求两个通道关闭、队列空闲、看门狗关闭、原位定时与本次相同，且设备未被其他应用使用。控制进程在 finally 中恢复并核验两路原配置。断电、强杀或拔线可能阻断恢复，需重新确认状态。只给普通用户授予目标节点权限。不要以 root 运行，不解绑串口驱动。

在 Ubuntu 上从实验目录运行。使用 .NET 11、本地 L3 包源和 libusb 开发头文件。此次只将与系统运行库匹配的开发包解压到测试目录。

```bash
set -e
cc -std=c11 -D_GNU_SOURCE -O2 -Wall -Wextra -Werror native.c -o usbfs
cc -std=c11 -D_GNU_SOURCE -O2 -Wall -Wextra -Werror -DVIA_LIBUSB \
  -I/usr/include/libusb-1.0 native.c -l:libusb-1.0.so.0 -o libusb
dotnet build -c Release --no-incremental -warnaserror \
  -p:RestoreSources="$PWD/../../../artifacts/packages" -p:RestorePackagesPath="$(mktemp -d)"
mkdir -p results
for i in {1..6}; do
  python3 -B run.py query "$i" "results/query$i.json"
  python3 -B run.py can "$i" "results/can$i.json" --isolated-can0-to-can1
done
```

`run.py` 预设本次 L3 DLL 哈希。若自行重建基线，先确认来源并用 `--baseline-sha256` 指定已验证的哈希，新数据单独归档。复测配对时，在同一测试路径分别从 a7aaa00 和本次候选构建 net11.0 Release，使用 `--no-incremental`，将各自 UsbSharp.dll 与同一份 LinuxPerf.dll、LinuxPerf.runtimeconfig.json、LinuxPerf.deps.json 放入 control 和 candidate 目录。将循环中的 run.py 换成 paired.py，并为输出另建空目录。独立诊断使用 `python3 -B trace.py`。复算脚本固定本次发布资产和配对版本身份，新构建按其哈希另行核验。
