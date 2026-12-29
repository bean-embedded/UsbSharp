# L3 · UsbSharp 0.2.0-preview.1 跨平台包验证

源码基于 `cfb650f`。在 Ubuntu x64 上使用 .NET SDK 11.0.100 打包、编译两个目标的消费项目，再把程序与包内原始 DLL 复制到 Windows 测试。所有设备操作均使用 .NET 11。两块 DM 板只做描述符、配置读取、命令接口声明与 `GET_VERSION`，没有写入 CAN 配置。

## 发布资产与设备覆盖

[验证摘要和 SHA-256](verification.json) 保存了各进程的结果。测试包的 SHA-256 为 `76e91cdc391878891f374b8a6bb632570dbcc7617f11de8cf643b78955bc2e68`。NuGet 元数据包含源提交。对同一版本重新打包时，请核对使用的源提交和 DLL，包文件的哈希可能随构建环境变化。

| 目标 | 运行环境 | 覆盖 |
|---|---|---|
| net11.0 | Windows x64 · S 型 AUS 2.0.3 | 事件池、IOCP 分别验证 |
| net11.0-windows | Windows x64 · 同一块 S 型 | 事件池、IOCP 分别验证，保留旧 API |
| net11.0 | 原生 Ubuntu x64 · D 型 AUD 2.0.1 | usbfs，使用临时节点权限，结束后恢复 |
| net11.0 | Linux KVM · dummy_hcd | Interrupt、EP0 STALL、运行中切换、失败重试、旧端点拒绝 |

四个 Windows 组合和 Ubuntu 真机各验证 32 次带保护字节的切片收发，并在四笔 IN 同时挂起时独立取消第三笔。第 1、2、4 笔依序收回应答，第三笔保留原令牌。自定义内存另测预取消、Pin 内取消、短读、写入、控制请求和 Unpin 时发起关闭。Windows S 型的设备描述符与直接控制读的 iProduct 分别为 4 和 2，测试只放行该已知差异，其余字段必须匹配。

通用 DLL 在 Windows、Ubuntu 和 KVM 内均为 `3cc7de43a39df13b995042e69c922c4046d3b41edccba812dc7902f15b8a7e1f`。KVM 中 16 次运行期切换排空了 64 笔目标读取，另一个接口的 16 笔读取正常完成。公开接口另测控制停顿分类、设置切换打断自定义内存和设置 7 上的三次回显。

Windows 包内 DLL 的 x64、x86 回归各通过 349/349。Linux 的 C 头文件 ABI、错误映射、声明失败回滚、断连、队列和切换注入均通过。SDK 包兼容检查覆盖两个目标的公共 API，并以本地 `0.1.0-preview.5` 包复核旧 Windows API。仓库外项目只使用新的本地包源和空缓存，逐字节对比消费目录和 nupkg 中的 DLL。库没有 libusb、libudev 或额外原生库依赖。

## Windows IOCP 短报文对照

S 型命令接口只使用一个挂起的 IN 和一笔 OUT。每次查询发起 IN 后提交 OUT，等两笔完成，逐字节比对预检通过 CRC、命令、ACK 和型号检查的完整应答。往返时间截止到收到应答，吞吐和 CPU 包含应答校验。分母是完整查询次数，每次包含两笔 USB 传输。各进程都设置零自旋，并在打开设备后核对实际启用 IOCP。

每轮使用 ABC、ACB、BAC、BCA、CAB、CBA 六组，每个位置一个新进程，先预热 4,096 次，再测 32,768 次。A、B 共用按旧 Windows 包编译的同一份调用方，只换库 DLL。C 按通用目标编译，改用按号声明。三组共用 [Program.cs](Program.cs) 的读写循环。

[第一轮](measurements.jsonl) 的 B 路径 P99 在 5/6 组中升高，因此追加[第二轮](measurements-2.jsonl)、[第三轮](measurements-3.jsonl)和[第四轮](measurements-4.jsonl)，保留所有样本。四轮共 24 组三路对照，热窗口 2,359,296 次查询，含预热 2,654,208 次，另有每进程一次预检。以下均为热窗口中位数。

| 调用路径 | 查询/s | 进程 CPU µs/查询 | 分配 B/查询 | 往返 P99 µs |
|---|---:|---:|---:|---:|
| A · Windows 0.1.0-preview.5 | 11,358.5 | 37.19 | 208.06 | 147.20 |
| B · Windows 0.2.0-preview.1 | 11,319.8 | 40.05 | 208.07 | 148.45 |
| C · 通用 0.2.0-preview.1 | 11,415.2 | 37.91 | 208.07 | 147.20 |

下面先在每组内比较，再取 24 个变化量的中位数。吞吐使用比值减一，其余使用差值。

| 对比 | 吞吐变化 | CPU µs/查询 | 分配 B/查询 | 往返 P99 µs |
|---|---:|---:|---:|---:|
| B 对 A | +0.003% | +2.62 | +0.002 | +0.60 |
| C 对 A | +0.749% | −1.67 | +0.004 | 0.00 |

通用目标未观察到额外的每笔任务分配。Windows 专用目标仍有 14/24 组 CPU 较高，差值范围为 −10.49 至 +16.69 µs/查询。其 P99 有 15/24 组较高，四轮配对中位数分别为 +2.35、+2.00、−2.30、−0.15 µs。CPU 和尾延迟仍需跟踪。本次追加样本属于探索性复测，未预设非劣效界限。结论限于 Windows IOCP 短报文，无法据此判定持续回环、Linux 性能或相对 LibUsbDotNet 的效率。

## 复测

在非 root 的 Linux x64 测试机上从仓库根目录执行。运行 `board` 前核实唯一目标板和节点权限。虚拟设备必须使用隔离测试机，按 [Gadget 验收](../../../docs/Linux-usbfs-Gadget验收.md) 准备内核和模块。

```bash
bash scripts/verify-linux-usbfs.sh
bash scripts/verify-portable-package.sh
dotnet artifacts/consumer/net11.0/UsbSharp.Portable.Contract.dll board 6632
USB_SHARP_PACKAGE_CONSUMER="$PWD/artifacts/consumer/net11.0" bash scripts/verify-linux-gadget.sh
```

把本地基线包 `UsbSharp.0.1.0-preview.5.nupkg` 也放入 `artifacts/packages` 后，可以在测试机运行以下命令。使用空缓存，避免重复构建同版本预览包时读到旧资产。

```bash
bench=benchmarks/experiments/portable-release
dotnet pack src/UsbSharp/UsbSharp/UsbSharp.csproj -c Release -o artifacts/compat \
  -p:EnablePackageValidation=true -p:PackageValidationBaselineVersion=0.1.0-preview.5 \
  -p:RestoreSources="$PWD/artifacts/packages"
dotnet build "$bench/Queries.csproj" -c Release -warnaserror \
  -p:RestoreSources="$PWD/artifacts/packages" -p:RestorePackagesPath="$(mktemp -d)"
```

把 `artifacts/consumer`、两个本地包和 `Queries` 的 `bin/Release` 复制到 Windows。用 `dotnet UsbSharp.Portable.Contract.dll board 6877` 分别验证两个消费目录。IOCP 组在各自的 runtimeconfig.json 副本的 `runtimeOptions.configProperties` 中设置 `"UsbSharp.WinUsb.UseThreadPoolIo": true`，用 `dotnet exec --runtimeconfig iocp.runtimeconfig.json UsbSharp.Portable.Contract.dll board 6877` 运行。

```powershell
# 在实验目录，指向已编译的两个调用方目录和两个包所在目录。每次给一个新输出文件。
python -B run.py dotnet ./bin/Release ../../../artifacts/packages new-run.jsonl
# 离线核对本次归档的运行顺序、计数、固件、库与调用方哈希，复算各列。
python -B run.py .
```
