# Linux usbfs L2 虚拟设备验收

在 Ubuntu 22.04.5 测试机上从源码编译 C# 探针、C 回环设备和 Linux 虚拟控制器。通过 [QEMU 脚本](../scripts/verify-linux-gadget.sh) 独立启动八次客户机，八次均通过，**共校验 1,088 对 Interrupt OUT/IN**。八次使用相同的库、测试程序和设备程序。二进制哈希、虚拟设备输出和探针输出见[逐次启动记录](../benchmarks/experiments/linux-usbfs-l2/gadget.jsonl)。在仓库根目录执行 `python3 -B benchmarks/experiments/linux-usbfs-l2/verify.py` 可复核已保存的结果。

## 测试拓扑

宿主内核为 `6.8.0-163-generic`，未启用 `CONFIG_USB_DUMMY_HCD`。使用本机已有的 `6.8.0-40-generic` 内核、匹配的头文件和模块，在 QEMU 6.2 + KVM 中启动只用内存的客户机。宿主以普通用户启动 QEMU，虚拟机不连接网络、不挂载宿主磁盘、不直通物理 USB 设备。D 型板及其 CDC 端口未参与。

- 客户机中 `dummy_hcd` 提供主机和设备两侧的虚拟控制器。[Raw Gadget](https://docs.kernel.org/usb/raw-gadget.html) 只在客户机测试环境中使用。由 [C 程序](../tests/UsbSharp.Linux.Tests/gadget/interrupt.c) 响应标准控制请求并在两个设置之间切换端点。选择 Raw Gadget 是为了让测试设备直接处理 GET_INTERFACE、SET_INTERFACE、EP0 STALL 和指定批次的回环。
- [C# 探针](../tests/UsbSharp.Linux.Tests/GadgetCases.cs) 作为客户机内的普通用户（有效 UID 1000）运行。与物理板卡共用 Linux 端设备发现、接口声明、usbfs ioctl 和 URB 队列。测试设备采用仅在该隔离环境中使用的标识 `f055:1102`，探针另行确认其 sysfs 路径属于 `dummy_hcd.0`。测试依赖不会进入 NuGet。
- 该环境验证传输行为和资源寿命。调度和包时序由内核模拟，不用于物理总线吞吐、P99 或 CPU 的对照。

## 场景与结果

| 接口 0 的设置值 | Interrupt IN | Interrupt OUT | 最大包长 | 每次启动的有效回环 |
|---|---|---|---:|---:|
| 0 | `0x85` | `0x03` | 16 B | 65 + 3 |
| 7 | `0x8a` | `0x06` | 32 B | 65 + 3 |

每次启动使用两个独立会话。第一个在准备阶段从 0 切到 7，第二个从 0 切到 7 再切回 0。每次按描述符中的值选端点，通过 GET_INTERFACE 复核。设置索引 1 作为设置值应被拒绝。本表只统计 #88 的准备阶段切换。后续双接口回归通过异步入口切换，详见下节。

每个设置先验证单笔定向取消、静默超时、EP0 不支持的请求以 EPIPE 结束。随后提交四笔 IN，用控制请求确认全部在途，取消第三笔，核对原令牌和第一、二、四笔各自的回环内容。另做 65 对收发，覆盖零长度、短包和满包，验证长度、逐字节内容和接收区尾部。最后关闭仍有挂起读取的会话，核对 `/proc/self/fd` 中目标 USB 节点和 eventfd 数量回到基线。

## 修复的端点快照问题

此前在同一接口先查询 IN，再单独查询 OUT，第二次解析描述符会替换对象并造成第一次选出的 IN 被误判为无效。该行为在虚拟机中复现。修复后，只有同一声明周期、活动设置号和完整配置内容都相同时才复用原快照。释放接口、切换再切回、配置内容变化或复核失败时旧快照失效。[无硬件回归](../tests/UsbSharp.Linux.Tests/SessionCases.cs) 覆盖重复查询、描述符变化、短读及重新声明。虚拟机另验证了来自两次查询的端点可配对收发。

## L3 契约评审期间的双接口扩展

新一批使用相同虚拟控制器，增加接口 1 的独立 Interrupt IN 端点 `0x8f`。接口 0 的四笔读取和接口 1 的一笔读取同时挂起后，用 `SetAlternateAsync` 在 0 和 7 之间交替切换。逐轮检查四个旧 Task 结束、旧端点被拒绝、另一接口的应答包含正确的轮次与设置号，以及新端点三次双向回环。最后由虚拟设备拒绝一次合法 SET_INTERFACE，验证接口 0 不再接受旧端点，显式重试可以恢复。控制器对测试设备的 STALL 行为只用于故障注入。

8 次冷启动共完成 128 次上述正常切换，另含 8 次故障及恢复。普通用户运行的独立 [L3 消费样例](../tests/UsbSharp.Portable.Contract/Consumer.cs) 也在每次启动内完成一次设置切换和 3 次回环。此次记录与前面的 1,088 对分开保存，见 [L3 逐进程输出](../benchmarks/experiments/linux-usbfs-l2/portable.jsonl)。

## 在测试机复跑

脚本当前面向 Ubuntu 22.04 x86-64、Linux 6.8 的未压缩 `.ko` 和 .NET 11 SDK。需要本地可读的客户机内核、匹配的 headers、`udc-core.ko`、`raw_gadget.ko`、静态 BusyBox、cpio、kmod、util-linux、gcc、gcc-12、make 和 qemu-system-x86。八次记录均使用 KVM。普通 CI 只编译 C#、检查 C 及 shell 语法并运行无硬件回归，不需要 KVM。

```bash
export PATH="$PWD/.dotnet:$PATH"   # SDK 位于当前测试目录时
export GUEST_KERNEL_RELEASE=6.8.0-40-generic
mkdir -p vm-kernel
wget -O vm-kernel/dummy_hcd.c https://raw.githubusercontent.com/torvalds/linux/v6.8/drivers/usb/gadget/udc/dummy_hcd.c
export DUMMY_HCD_SOURCE="$PWD/vm-kernel/dummy_hcd.c"
bash scripts/verify-linux-usbfs.sh
bash scripts/verify-linux-gadget.sh
```

脚本校验 [Linux v6.8 上游源文件](https://github.com/torvalds/linux/blob/v6.8/drivers/usb/gadget/udc/dummy_hcd.c) 的 SHA-256 并仅在临时目录构建模块。已备妥同版模块时，可设置 `DUMMY_HCD_KO` 指向该文件。若内核放在其他位置，用 `GUEST_KERNEL_IMAGE` 指明。运行结束检查客户机输出的最终通过标记，清理临时目录。
