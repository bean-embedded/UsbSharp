# Linux usbfs L2：异步 URB 原型与验收

**状态：L2 部分通过，暂不接入公开 API。** 独立的 `UsbSharp.Linux` 原型在 Linux x86-64 直接操作 usbfs。不改变 Windows 的 WinUSB/IOCP 路径，不新增 NuGet 资产，也不依赖 libusb 或 libudev。这里使用完整数组：Bulk/Interrupt 在请求期间固定数组；异步控制传输使用 8 字节 setup 和独立数据阶段缓冲区。请求返回真实完成长度；等待原始 Task 完成后才可复用缓冲区。

## 实现边界

- 同一设备 fd 进入异步模式前完成 claim 和端点选择。按 `bInterfaceNumber` 选择接口；多备用设置接口用 `GET_INTERFACE` 查询。支持准备阶段的 `SETINTERFACE` 和快照失效；尚未实现异步会话运行中的接口切换。默认不 detach、不 reset、不切换设备配置。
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

**待完成：** 在原生 Linux USB 直连上先跑 C 对照，再跑 C# 深度 4 定向取消与物理拔插；增加可测试 Interrupt、多备用设置切换的 gadget/设备。当前 WSL 内核未启用 `CONFIG_USB_GADGET`，不能充当 `dummy_hcd` 环境。未完成项不以超时重投、清管道或 reset 掩盖；L3 暂不放行。

## 复测

在 WSL 或原生 Linux 的仓库根目录，以普通用户运行：

```bash
export PATH="$HOME/.dotnet:$PATH"
bash scripts/verify-linux-usbfs.sh
probe=tests/UsbSharp.Linux.Tests/bin/Release/net11.0/UsbSharp.Linux.Tests.dll
dotnet "$probe" board-l2
dotnet "$probe" board-l2-depth4
dotnet "$probe" board-l2-cancel   # 当前 WSL 上是已知未通过的用例
cc -D_GNU_SOURCE -std=c11 -Wall -Wextra -Werror tests/UsbSharp.Linux.Tests/board-urb-reference.c -o /tmp/usbsharp-board-ref
/tmp/usbsharp-board-ref /dev/bus/usb/001/002 keep    # 替换为探针发现的实际节点
/tmp/usbsharp-board-ref /dev/bus/usb/001/002 cancel
```

WSL 转发断开复测从 Windows 运行 `./scripts/verify-usbfs-wsl-detach.ps1 -BusId 3-2`，先确认已构建探针且 WSL 挂了对应设备。脚本见到四笔在途才断开转发，测试结束重新附加。
