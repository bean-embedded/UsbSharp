# Linux usbfs L1：开发与验收

本批为 Linux x86-64 内部原型，未并入公开 NuGet，不修改 Windows 读写路径。运行时通过 libc `open` / `ioctl` 调用 usbfs，不链接 libusb 或 libudev。C 仅用于测试目标机器的 UAPI。尚未实现 URB 异步传输、监听或自动解绑驱动。

## 普通用户运行

需要 .NET 11 SDK；ABI 测试另需 C 编译器、libc 开发头及 `linux/usbdevice_fs.h`。在仓库根目录执行：

```bash
export PATH="$HOME/.dotnet:$PATH"  # 用户本地 SDK 的安装位置
bash scripts/verify-linux-usbfs.sh
project=tests/UsbSharp.Linux.Tests/UsbSharp.Linux.Tests.csproj
dotnet run --project "$project" -c Release --no-build -- probe 34b7 6877
dotnet run --project "$project" -c Release --no-build -- probe 34b7 6877 --claim 2
```

第一条 probe 只打开唯一匹配项、核对设备描述符并读取当前配置。第二条额外声明并释放描述符中的接口号 2，不能用 Windows 的关联接口索引替代。退出 3 表示没有唯一匹配且未打开设备。匹配多个同型号设备时拒绝猜测。已绑定的驱动不会被卸载；`errno 16`（EBUSY）原样报告。打开时核对 VID/PID 可以拒绝不同型号占用旧地址，不能区分同型号的两台实体。

## WSL 转发及权限

保持一个 Ubuntu-22.04 终端打开，先关闭正在使用板卡的 Windows 程序。Windows 安装 `usbipd-win` 后，在管理员 PowerShell 执行 `usbipd list` 找到 `34b7:6877`，执行 `usbipd bind --busid <BUSID>`；再执行 `usbipd attach --wsl --busid <BUSID>`。结束后 `usbipd detach --busid <BUSID>` 交还给 Windows。WSL 不可见设备时，先排查转发而不是改库。详见 [Microsoft WSL USB 指南](https://learn.microsoft.com/windows/wsl/connect-usb)。

权限示例：若普通用户打开目标节点返回 `errno 13`，在使用 udev 的系统中将以下一行放入 `/etc/udev/rules.d/70-usbsharp-usb2canfd.rules`。仅授权目标设备，须有 `plugdev` 组且运行用户属于该组。`sudo udevadm control --reload-rules` 后重新附加设备，再以普通用户跑探针。不要以 sudo 跑验收或改整个 USB 目录权限。

```udev
SUBSYSTEM=="usb", ENV{DEVTYPE}=="usb_device", ATTR{idVendor}=="34b7", ATTR{idProduct}=="6877", GROUP="plugdev", MODE="0660"
```

## 本轮证据与剩余门槛

- WSL2 Ubuntu 22.04.5，Linux `6.6.87.2-microsoft-standard-WSL2` x86-64，SDK 11.0.100，uid 1000。Release 编译与 C 头文件探针通过。`usbdevfs_ctrltransfer` 大小 24 B、7 个字段偏移、3 个 ioctl 号和打开标志与托管定义一致。
- 临时 sysfs 树：过滤非目标和接口条目、枚举期间消失、总线和地址格式。实际 libc 调用：不存在的节点（ENOENT）、无读写权限（EACCES）、非 USB fd（ENOTTY）。注入控制结果：不同型号复用地址、活动配置值与枚举索引不等、短描述符、EBUSY 后重试、重复 claim/release 与 Dispose。
- Windows Release 回归：x64、x86 各 348/348。

### USB2CANFD-S 真机：WSL2 + usbipd-win 5.3.0

- Windows 将 `34b7:6877`（BUSID `3-2`）转发到 Ubuntu-22.04。规则未安装时，普通用户打开节点得到真实 `EACCES`（13）。加入上面的 VID/PID 专属规则后重挂，节点权限变为 `root:plugdev 0660`，无需 root 运行探针。
- 普通用户分别运行只读和 `--claim 2` 两种探针：设备复核成功，活动配置值 `1`，接口号 `0,1,2,3,4`，接口 `2` 成功声明并释放。
- 普通用户的独立进程先用 usbfs 占用接口 `2`，探针返回真实 `EBUSY`（16）。占用进程释放后，探针立即重新成功声明并释放该接口。
- 用 `usbipd detach` 模拟移除后，探针报告匹配 `0` 台并退出 `3`；重新附加后，设备节点由 `/dev/bus/usb/001/003` 变为 `/dev/bus/usb/001/004`，描述符读取和 claim/release 再次通过。

上述结果验证了 WSL2 下的 L1 真机路径；转发断开不是原生 Linux 物理拔插验收，也没有覆盖带在途 URB 的断连或排空。
