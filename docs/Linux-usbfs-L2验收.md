# Linux usbfs L2：异步 URB 原型与验收

**状态：L2 部分通过，暂不接入公开 API。** 独立的 `UsbSharp.Linux` 原型在 Linux x86-64 直接操作 usbfs。不改变 Windows 的 WinUSB/IOCP 路径，不新增 NuGet 资产，也不依赖 libusb 或 libudev。这里使用完整数组：Bulk/Interrupt 在请求期间固定数组；异步控制传输使用 8 字节 setup 和独立数据阶段缓冲区。请求返回真实完成长度；等待原始 Task 完成后才可复用缓冲区。

## 实现边界

- 同一设备 fd 进入异步模式前完成 claim 和端点选择。按 `bInterfaceNumber` 选择接口；多备用设置接口用 `GET_INTERFACE` 查询。支持准备阶段的 `SETINTERFACE` 和快照失效；运行期间可用 `SetAlternateAsync` 切换，按目标接口排空后重新确认设置。默认不 detach、不 reset、不切换设备配置。
- 会话拥有一个后台线程和 `eventfd`。只有该线程提交、reap、discard 或关闭设备 fd。`poll(POLLOUT)` 唤醒后，非阻塞收割按精确 URB 地址匹配；有界循环避免一直收割而饿死提交。取消回调只唤醒拥有者，不持有旧 URB 地址。任务续体不在收割线程同步执行。
- `DISCARDURB` 成功或竞态 `EINVAL` 都不表示缓冲区已归还。原始 URB 被 reap 后才解 pin 并发布任务结果。正常完成在取消竞态中获胜时返回成功；定向取消携原令牌；请求期限用 `TimeoutException`。失败只报告内核提供、且经边界校验的部分长度。
- 若检测到断连，先收割内核已保存的完成；无法再收割时先关最后一个私有 fd，随后失败收尾。关闭会话等待正常排空；两秒收割宽限用尽则先关 fd，不等另一个 USB 事件。这不是对内核 ioctl 或 close 本身的耗时承诺。首轮要求 `USBDEVFS_CAP_REAP_AFTER_DISCONNECT`。参考 [Linux v6.6 `devio.c`](https://github.com/torvalds/linux/blob/v6.6/drivers/usb/core/devio.c) 的 `proc_reapurbnonblock`、`proc_unlinkurb`、`usbdev_release` 和 [usbfs UAPI](https://github.com/torvalds/linux/blob/v6.6/include/uapi/linux/usbdevice_fs.h)。

## 实测

Ubuntu 22.04 WSL2 x86-64、Linux `6.6.87.2-microsoft-standard-WSL2`、.NET `11.0.100`、usbipd-win `5.3.0`、普通用户、DM-USB2CANFD-S 固件 AUS 2.0.3。命令接口 `1`，Bulk IN `0x82` / OUT `0x02`。下表不是原生 Linux 性能或物理拔插验收。

| 用例 | 结果 |
|---|---|
| ABI 和注入回归 | 56 B `usbdevfs_urb`、字段偏移、ioctl、`pollfd` / `eventfd` 常量均通过 C 头文件比对。覆盖取消后仍须 reap、竞态 `EINVAL`、成功获胜、投递失败、超时、部分数据与零长度、静默关闭、无法继续收割时先关 fd。 |
| 异步 Control IN | 请求 64 B，实际 18 B，解析结果与 L1 同步读到的设备描述符一致。 |
| Bulk IN/OUT，深度 4，不取消 | 32 轮，128 个 `GET_VERSION` 短应答通过帧头、长度及 CRC 校验；深度 1 读到 42 B。 |
| 静默期限与关闭 | 无数据的读以自身到期错误收尾；四笔挂起的读在关闭时全部结束，随后重开与 claim 成功。 |
| 带四笔在途的转发断开 | 四笔均返回 `ESHUTDOWN`（108），会话关闭；板卡重新挂回 WSL。 |
| 深度 4 定向取消第三笔 | **端到端未通过。** 第三笔携原令牌取消，前两笔各收到正确的 42 B 应答，第四笔没有收到预期应答并超时。 |

独立 **C/usbfs** 程序（不加载托管库、不链接 libusb）复现最后一项：不取消时四笔均收到、通过 CRC；取消第三笔时 `REAP` 返回该 URB、状态 `-ENOENT`，前两笔收到 42 B，第三条 OUT 已成功写出 7 B，但剩下的 IN 没有在期限内返回。证据只说明不需要 C# 队列即可复现，尚未区分 USB/IP、驱动、板卡。另有一次诊断在给单备用设置接口显式设置 `0` 后，后续重开时深度 1 收包超时；重新附加后读取恢复。主测不主动重设已经处于唯一备用设置的接口，不把上述诊断视为切换已验收。

## 原生 Ubuntu 直连：DM-USB2CANFD-D

Ubuntu 22.04.5 x86-64、内核 6.8.0-163-generic、GCC 11.4、.NET SDK 11.0.100。源码在测试机编译，ABI 和无硬件回归通过。sysfs 枚举到 `34b7:6632`，配置 1，命令接口 1 的 Bulk IN/OUT 为 `0x82/0x02`。接口 3、4 由 cdc_acm 占用，未解绑。测试时临时授权设备节点给普通用户，结束后恢复原权限。

首次直连时，控制请求在定向取消测试之前就已超时。C# 打开时两次读取 18 B 设备描述符均返回 `ETIMEDOUT` (110)。独立 Python usbfs 控制请求 `GET_DESCRIPTOR`、`GET_CONFIGURATION` 也返回 110，内核日志记录 `ret -110`。独立 C/usbfs 的 `keep` 模式成功声明接口 1 并完成 7 B OUT，第一笔 IN 等待超时。sysfs 中的枚举信息不能证明当前控制传输可用。

重新插拔后，节点由 `001/005` 变为 `001/006`，控制读与 claim/release 均成功。D 型返回的版本标识是 `AUD 2.0.1`（构建 `0276bdb`）。原先仅接受 `AUS` 的测试程序在已收到首个合法应答后拒绝了解析。探针现将 `34b7:6632` 和 `34b7:6877` 分别与 `AUD` 和 `AUS` 配对，交换 PID 的反向用例也已通过。此次未修改传输引擎。

| 深度 4 正式对照 | C/usbfs | C# UsbSharp/usbfs |
|---|---:|---:|
| 不取消，四笔都收到应答 | 256/256 轮 | 256/256 轮 |
| 取消第三笔，第一、二、四笔按序收到应答 | 256/256 轮 | 256/256 轮 |
| 上述两项合计的 42 B 有效应答 | 1,792 | 1,792 |

共 8 组，奇数组先 C 后 C#，偶数组交换顺序。每组每种模式用 32 个独立 C 进程各跑一轮，C# 在一个进程内用同一会话连跑 32 轮。C 的第三笔均以 `-ENOENT` 收回，C# 的第三笔均携原令牌取消。两端都校验长度、命令、ACK、型号与 CRC。C# 同时逐字节比较预读应答。另在每组跑一次静默超时和四笔关闭排空后重开，8/8 通过。统计不含 C# 的 24 个深度 1 预读和前期诊断。

[逐进程记录](../benchmarks/experiments/linux-usbfs-l2/native-d.jsonl)保存输出、环境和二进制哈希。可在仓库根目录执行 `python3 -B benchmarks/experiments/linux-usbfs-l2/verify.py` [离线核对](../benchmarks/experiments/linux-usbfs-l2/verify.py)。这里只比较正确性，进程模型不同，不能比较性能。

### 四笔在途时物理拔插

在同一台原生 Ubuntu 主机上使用上述 D 型板和同一份探针（`872f496`）。本次实拔 1 次，重插后复测的数据与前八组分开统计。[内核事件与探针输出](../benchmarks/experiments/linux-usbfs-l2/physical-d.json)可用同一条 `verify.py` 命令核对。

1. 端点 `0x82` 提交四笔 512 B 读取，随后一笔控制请求完成时四个 Task 仍全部挂起。此时拔下 USB 线。
2. 四个 Task 全部以 USB 错误结束。按提交顺序，第一笔为 `EPROTO`（71），其余三笔为 `ESHUTDOWN`（108）。没有请求超时，`DisposeAsync()` 在探针的 8 秒保护期限内返回。日志没有记录精确排空耗时。一次实测的错误分布不约束其他主机的返回顺序或错误码。
3. 内核在同一物理端口 `1-8` 记录设备号 6 移除、设备号 7 重新枚举。旧节点消失，新的普通用户进程打开 `/dev/bus/usb/001/007`，重新声明接口 1。C# 32 轮正常读取和 32 轮定向取消第三笔均通过，共校验 224 个深度 4 应答。C 对照也分别通过 1 轮。另验静默超时、关闭重开和释放接口，临时设备权限已恢复。

实际拔插验证的是任务终态、关闭和重新打开。补充的 [无硬件回归](../tests/UsbSharp.Linux.Tests/UrbCases.cs) 在同一进程内按不同于提交的顺序注入上述错误，核对每个任务的错误归属、四块缓冲数组可被 GC 回收、设备只关闭一次，以及旧令牌触发后新队列仍能完成读取。本次实拔未直接统计原生分配或 fd 泄漏。

## 虚拟设备补测

在测试机上用 KVM 启动隔离的 Linux 客户机，8 次独立启动均通过，验证 Interrupt IN/OUT、准备阶段的备用设置 0 和 7、EP0 STALL 后继续传输、零长度包、四笔读中的定向取消、静默关闭及句柄计数。共校验 1,088 对 Interrupt 回环，详见 [Gadget 验收记录与复测方法](Linux-usbfs-Gadget验收.md)。

### 剩余验收

D 型原生直连与 S 型 WSL2 的设备、固件、内核和传输路径都不同。D 型成功仍无法解释 S 型第四笔超时。仍需同一块 S 型的原生直连对照。Interrupt 和多备用设置已由虚拟设备覆盖，物理板卡测试尚未覆盖这两项。运行中的异步切换已通过双接口虚拟设备验证，见 [L3 契约和实测](阶段11-L3跨平台API评审稿.md)。

## 复测

在 WSL 或原生 Linux 的仓库根目录，以普通用户运行：

```bash
export PATH="$HOME/.dotnet:$PATH"
bash scripts/verify-linux-usbfs.sh
probe=tests/UsbSharp.Linux.Tests/bin/Release/net11.0/UsbSharp.Linux.Tests.dll
# D 型请在各 board-l2 命令后加 6632；省略参数时仍为 S 型 6877。
dotnet "$probe" board-l2
dotnet "$probe" board-l2-depth4
dotnet "$probe" board-l2-cancel   # 当前 WSL 上是已知未通过的用例
cc -D_GNU_SOURCE -std=c11 -Wall -Wextra -Werror tests/UsbSharp.Linux.Tests/board-urb-reference.c -o /tmp/usbsharp-board-ref
/tmp/usbsharp-board-ref /dev/bus/usb/001/002 keep    # 替换为探针发现的实际节点
/tmp/usbsharp-board-ref /dev/bus/usb/001/002 cancel
```

原生 D 型实拔用 `dotnet "$probe" board-l2-disconnect 6632`，见到 `READY 4 pending URBs` 后再拔线，检查四笔终态和会话关闭。重插后重新枚举节点，再跑 `dotnet "$probe" probe 34b7 6632 --claim 1`。请仅在设备空闲且可中断连接时做此项测试。

WSL 转发断开复测从 Windows 运行 `./scripts/verify-usbfs-wsl-detach.ps1 -BusId 3-2`，先确认已构建探针且 WSL 挂了对应设备。脚本见到四笔在途才断开转发，测试结束重新附加。
