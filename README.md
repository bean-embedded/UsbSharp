# UsbSharp

使用 C# 调用 Windows 系统 WinUSB API 的 USB 库，目标是支持同步/异步传输、设备发现、热插拔和可测量的性能优化。

当前实现处于阶段 02：设备接口枚举、打开和资源释放。传输 API 仍在开发中。

需要 Windows 和 .NET 11 SDK。库、示例和测试统一使用 `net11.0-windows`，不依赖第三方包。

`global.json` 以 11.0.100 为 SDK 基线，允许使用更新的 11.0 正式版 SDK。默认优先查找仓库内 `.dotnet/`，再查找 dotnet 主机安装的 SDK；私有工具目录不提交到 Git。

参考：[global.json 的 SDK 版本和搜索路径规则](https://learn.microsoft.com/en-us/dotnet/core/tools/global-json)。

## 当前用法

```csharp
using UsbSharp;
using UsbSharp.Discovery;

// 使用设备固件/INF 注册的设备接口类 GUID。
Guid interfaceClass = new("替换为实际设备接口类 GUID");
IReadOnlyList<UsbDeviceInfo> devices = UsbDeviceEnumerator.Enumerate(interfaceClass);

foreach (UsbDeviceInfo info in devices)
{
    using UsbDevice device = UsbDevice.Open(info.DevicePath);
    Console.WriteLine(device.DevicePath);
}
```

枚举返回已存在接口的信息快照，不打开设备。GUID 决定枚举范围；返回路径并不表示该接口一定使用 WinUSB。Open 要求路径由 WinUSB 驱动支持，失败时抛出携带操作名和原生错误码的 `UsbException`。

参考：[SetupDiGetClassDevsW](https://learn.microsoft.com/en-us/windows/win32/api/setupapi/nf-setupapi-setupdigetclassdevsw)、[WinUsb_Initialize](https://learn.microsoft.com/en-us/windows/win32/api/winusb/nf-winusb-winusb_initialize)。

## 构建和测试

在仓库根目录执行：

```powershell
./scripts/verify.ps1
# 本机额外装有 x86 .NET 11 运行时时：
./scripts/verify.ps1 -IncludeX86
```

测试工程是无需第三方测试包的控制台回归程序，失败时返回非零退出码。它直接引用正式库，包含 ABI、DLL 导出、资源回滚和枚举测试。运行真实 Windows SetupAPI 枚举和普通文件的初始化失败路径，不打开真实 USB 设备进行传输。GitHub Actions 执行同一验证脚本。

x86 验证优先使用仓库内 `.dotnet-x86/dotnet.exe`，否则使用系统安装的 x86 dotnet；两者都需要具备 .NET 11 x86 运行时。

## 控制台示例

```powershell
dotnet run --project samples/UsbSharp.Console -- enumerate '实际设备接口类 GUID'
dotnet run --project samples/UsbSharp.Console -- open '实际设备接口路径'
```

open 命令仅打开并释放指定 WinUSB 接口；目前没有读写命令。

开发进度、测试范围与下一阶段任务见 [开发进度](docs/开发进度.md)。
