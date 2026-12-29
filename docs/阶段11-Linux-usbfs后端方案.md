# 阶段 11 提案：Linux usbfs 后端

L3 已进入 `0.2.0-preview.1` 本地预览包。[跨平台公开 API](公开API.md) 和[包级验证](../benchmarks/experiments/portable-release/README.md) 记录了当前支持范围。下文保留各阶段的设计背景和验收目标。

L1 已完成 WSL2 真机验证。L2 深度 4 定向取消和四笔在途物理拔插在 D 型原生 Linux 直连通过，Interrupt 和运行期间的多备用设置切换已通过 [Gadget 验收](Linux-usbfs-Gadget验收.md)。S 型 WSL2 的第四笔超时仍待同板对照，见 [L2 验收记录](Linux-usbfs-L2验收.md)。Windows `0.1.0-preview.5` 的 API 与 IOCP 完成路径作为回归基线。

## 1. 范围与包结构

一个 `UsbSharp` 包，建议先保留 `net11.0-windows` 资产，增加 `net11.0` 可移植资产。可移植资产在运行时按 OS 选择后端；Windows 上也应可运行公共子集。首轮认证 Linux x64/glibc，arm64/glibc 在相应 ABI、集成测试与设备验收后标为支持。macOS、musl 和 32 位 Linux 不在首轮承诺中。Linux 支持的是主机模式；不写内核驱动，不分发 C shim，不依赖 libusb 或 libudev。C 仅用于 CI ABI 探针、虚拟测试设备和独立对照。

共享描述符解析、端点快照、调用方缓冲区契约和通用错误分类。打开会话时绑定后端，提交与完成走各后端自己的实现；不要求 IOCP 和 usbfs 共用原生请求基类、队列或等待线程。先建 Linux 内部原型，跨平台入口通过后再接公开 API，不先大改 Windows 热路径。

现有 `UsbEndpoint` 构造函数接收 `WinUsbPipeInformation`：改由 Windows 适配器翻译为中立字段。`UsbDeviceInfo(string DevicePath, Guid InterfaceClassGuid)` 为公开位置记录；保留现有构造、解构及 Windows 枚举语义。建议新增中立的发现快照及入口（暂名 `UsbDiscovery.Find(vendorId, productId)`），避免 Linux 填假 GUID。Windows 发现可返回可打开的 WinUSB 功能，Linux 返回设备节点；不要承诺两边枚举条数相同。公共接口选择以描述符 `bInterfaceNumber` 为键；暂名 `device.ClaimInterface(number)`，返回会话拥有的接口视图。Windows 在可访问的初始/关联接口中按描述符号解析；既有 `GetAssociatedInterface(index)` 保持原义。Linux 已打开不等于已 claim；按请求占用接口，设备退出时释放，不接管不相关接口。

第一版交付：VID/PID 发现、打开、设备与配置描述符、claim/release、选择备用设置、控制传输、Bulk/Interrupt IN/OUT、取消与关闭排空。控制端点异步也走 URB，持有 8 字节 setup 和对应数据阶段缓冲区。端点快照绑定会话、接口、备用设置值和代数，切换前排空、切换后重新查询。首版支持范围外的 API 明确报告不支持；WinUSB RAW_IO 等策略不伪装成 Linux 能力。中心化热插拔监听、持续读会话、等时、bulk streams、自动 detach、mmap 均后置。拔出时在途 I/O 能正确退出是首版必做，不依赖监听器。

## 2. Linux 数据路径

- **发现/权限**：sysfs 枚举设备条目，读取 VID/PID、总线/设备号、可用拓扑或序列号；从 `/dev/bus/usb/BBB/DDD` 以 `O_RDWR | O_CLOEXEC` 打开私有 fd。地址可复用，打开后复核描述符与可用身份信息；只有同 VID/PID 又无序列号时不承诺识别同一实体。区分无权限和消失。交付按设备匹配的最小 udev 权限示例，不建议 root 或全局放开 USB 节点。
- **接口**：`USBDEVFS_CLAIMINTERFACE` 忙则保留 `EBUSY`，可查询占用驱动用于诊断。默认不 detach、不切换活动配置、不复位整机。描述符枚举索引不是备用设置值；需要时向设备确认当前设置，不默认猜为 0。
- **异步**：第一版每个活跃会话一个拥有者线程、一个私有设备 fd、一个非阻塞 `eventfd`。调用方入队并唤醒；拥有者用 `poll` 等待设备 fd 的 `POLLOUT`（usbfs 完成就绪）和控制 fd 的 `POLLIN`。醒来收割 `USBDEVFS_REAPURBNDELAY` 到 `EAGAIN`，按返回的**原始 URB 指针**匹配，读取 `status` 和 `actual_length`。同一唤醒可收多笔，挂起读取不占一个线程。若命令和完成持续到达，设置每轮处理预算以免取消饿死。批次大小和跨设备共享 epoll 要用数据决定。
- **生命周期**：`Queued → Submitted → Reaped → Released → Task 完成`。提交失败不进入在途表；成功后 URB 和数据均保持地址稳定。取消回调只登记原因并唤醒；已提交的只对该 URB 做 `DISCARDURB`，不能把 discard 成功或 `EINVAL` 当作已经收回。截止时间和调用者取消分别记录；成功完成赢得竞态时返回实际字节数，取消终态才按对应原因报告超时或携原令牌的取消。失败时仅保留内核报告且通过边界校验的部分数据，不自行估算。锁内不运行用户续体；首版用异步续体隔离拥有者，不能让同步等待另一笔请求的用户代码堵死收割线程。自定义 `MemoryManager.Pin/Unpin` 可重入，不能在设备锁内调用，也不能让用户 `Unpin` 阻塞唯一收割线程。
- **断连兜底**：`POLLHUP/POLLERR` 先停止接纳，再尽量收割，不能看到 HUP 就释放全部 pin。启动探测 `USBDEVFS_GET_CAPABILITIES`，首个预览可要求 `CAP_REAP_AFTER_DISCONNECT`。若 fd 已无法收割但登记表仍非空，只允许在无并行 ioctl、关闭最后一个私有 fd 并验证内核 release 边界后统一失败收尾。没有验证过该边界的内核/架构不列入支持矩阵。旧取消工作项必须带操作身份；设备重开、槽复用后不得影响新请求。
- **Interop**：`LibraryImport` 调系统 libc，`errno` 在失败时立即捕获，与 URB 的负 `status` 分开；错误对象保留平台、原码和操作。测试用 C 探针对目标架构头文件输出 `sizeof`、`offsetof`、ioctl 请求号，包括 `REAPURBNDELAY` 的指针输出；与 C# 布局逐项比对，不靠手抄另一架构常量。固定托管内存只保证地址稳定，不承诺 USB 零拷贝。

## 3. 分批交付与放行条件

| 批次 | 交付 | 通过才进入下一批 |
|---|---|---|
| L1 平台骨架/发现 | ABI 探针、sysfs 发现、usbfs 打开/描述符/claim/release、只读示例 | x64 ABI 比对；无 libusb 的干净 Linux 环境可用普通用户打开指定设备；无权限、忙、枚举后拔除有不同结果；Windows 既有回归保持通过 |
| L2 异步与排空 | Bulk/Interrupt/Control URB、截止时间、单笔取消、关机排空 | 虚拟 USB 和真机覆盖四笔 IN 取消第三笔、完成与取消同时发生、短读、零长度、拔出且无后续事件、关闭重开；验证每笔只释放一次、无 pin/fd 泄漏 |
| L3 可移植 API/打包 | 中立发现和按号接口视图、公开读写、能力边界、外部消费项目 | 同一份应用代码在 Windows/Linux 编译运行；两个 TFM 在 Windows 均验，Linux 使用通用资产；实测 Windows 热路径不回退 |
| L4 性能/扩展 | 原生 Linux x64 基线；arm64 认证；按需扩展会话和监听 | 同板同配置同深度，与最小 C/usbfs 共用相同传输尺寸、并发、完成计数口径，交错运行；记录全进程 CPU/笔、分配/笔、校验吞吐、P99、取消排空、线程数和空闲 CPU。先测短报文深度 1 与持续回环深度 4，不用 Windows 成绩代替 Linux 验收 |

CI 分三层：无特权 mock 做状态机和故障注入；隔离的 VM 用 `dummy_hcd` + Raw Gadget 验证 claim/submit/discard/reap、Interrupt 收发与多备用设置；原生 Linux 物理主机做实拔、重开、吞吐和 CPU。USB2CANFD-S 只是已有验证设备，至少增加一个非 CAN 的通用回环或多接口 gadget。WSL/USB 转发可做联调，不作为原生 CPU 的验收机。

L1 的 ABI、用户权限和接口声明见 [L1 验收记录](Linux-usbfs-L1验收.md)。[L3 跨平台 API 评审稿](阶段11-L3跨平台API评审稿.md) 记录了合入公开项目之前的原型。

## 4. L4 如何参考原生 C libusb

L4.1 已完成原生 Ubuntu x64 三路基线，L4.2 已完成首个端点校验分配实验。[测试记录与复测方法](../benchmarks/experiments/linux-l4/README.md) 包含 D 型板短报文和 CAN0 至 CAN1 物理回环。对照程序使用测试机已有的 libusb 1.0.25，下面的 1.0.30 是设计参考版本。

参考版本固定为 [libusb v1.0.30 的 Linux usbfs 后端](https://github.com/libusb/libusb/blob/v1.0.30/libusb/os/linux_usbfs.c) 和[异步事件处理](https://github.com/libusb/libusb/blob/v1.0.30/libusb/io.c)。Linux UAPI 决定 ioctl 和 ABI，UsbSharp 的公开契约决定何时完成 Task、归还缓冲区。参考上游行为和测试场景，以 C# 独立实现，不移植源码。库、NuGet 和普通 CI 不加载或分发 libusb；只有可选的独立 C 对照程序链接 libusb。

| 参考点 | L4 的验证方法 |
|---|---|
| Bulk 拆分、短包和部分提交失败 | 用大块 IN/OUT 对比单 URB 与按内核能力拆分。一笔逻辑读拆为四个 URB 时，分别测试第二个收到短包、第三个提交失败；逐个核对已接纳 URB 的终态、返回字节及缓冲区归还时机。不照搬固定分块大小。 |
| 取消、超时、断连时的完成收割 | 将 libusb 的多 URB 边界作为 L2 单笔排空回归的扩展；覆盖取消和完成同时到达、断连时已有完成待收割。用结果和资源寿命比较，不把 libusb 的错误枚举当成 UsbSharp 的 API。 |
| 事件循环的收割批量与公平性 | 对比单设备满载和多设备一忙一闲；每次只改变一个参数，如单轮最多收割多少个完成。记录 CPU、每次唤醒的完成数，以及另一设备的 P99 与取消排空延迟，不直接照搬上游批量阈值。 |

性能对照分三路：**A 最小 C/usbfs，B 原生 C/libusb 异步 API，C UsbSharp/usbfs**。A 是直接 syscall 路径的实测参照，不是理论下限；B 是成熟实现的外部参照，不是通过条件。固定内核、设备、端点、传输尺寸、并发深度和数据校验，交错运行。主指标按每笔完成的**逻辑传输**计算全进程 CPU；大块负载同时列出有效 MiB/s、CPU/MiB 和 URB 数，避免拆分更多的一方仅因分母变大而显得更快。先以 A/B/C 找差距，再对 UsbSharp 单项改动做前后配对；无 libusb 环境的包安装和真机读写仍是独立放行项。

### 对照资料

- Linux UAPI：`include/uapi/linux/usbdevice_fs.h`；实现：`drivers/usb/core/devio.c`，重点看 `usbdev_poll`、`proc_unlinkurb`、`proc_reapurbnonblock`、`usbdev_release`。参考基线源码 https://github.com/torvalds/linux/blob/v6.6/drivers/usb/core/devio.c 和 https://github.com/torvalds/linux/blob/v6.6/include/uapi/linux/usbdevice_fs.h 。
- Linux sysfs ABI：`Documentation/ABI/stable/sysfs-bus-usb`；设备权限：https://www.freedesktop.org/software/systemd/man/latest/udev.html 。
- 内核 gadget 测试：https://docs.kernel.org/usb/gadget-testing.html ；.NET 目标框架：https://learn.microsoft.com/dotnet/standard/frameworks 。
