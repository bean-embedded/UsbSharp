# UsbSharp

UsbSharp 让 C# 程序通过 Windows 的 WinUSB 驱动访问 USB 设备。你可以按 VID/PID 或接口类 GUID 查找设备，发送控制请求，读写 Bulk、Interrupt 端点，也可以监听插拔。应用代码可以直接使用数组、`Span<byte>` 或 `Memory<byte>`。

## 安装

应用的目标框架设为 `net11.0-windows`。设备的目标接口需要绑定 WinUSB 驱动。当前提供本地 NuGet 预览包 `0.1.0-preview.5`。在仓库根目录用 .NET 11 SDK 打包，然后给你的项目添加引用。

```powershell
dotnet pack src/UsbSharp/UsbSharp/UsbSharp.csproj -c Release -o artifacts/packages
dotnet add C:/Projects/MyApp/MyApp.csproj package UsbSharp --version 0.1.0-preview.5 --source ./artifacts/packages
```

普通 `ReadAsync` / `WriteAsync` 默认使用事件池。要启用 Windows IOCP 后端，请在第一次打开设备前调用 `AppContext.SetSwitch("UsbSharp.WinUsb.UseThreadPoolIo", true)`。每笔读写仍返回独立的 `Task<int>`。[IOCP 使用说明](docs/公开API.md#普通异步管道的-windows-线程池完成方式)

## 查找设备并读取一次

下面的程序用 `34B7:6877` 查找 USB2CANFD，在初始接口的 `0x83` Bulk IN 端点读取一份状态报告。换用其他设备时，请按它的协议替换两个 ID 和端点地址。多个设备匹配时，可用 `DevicePath` 让用户选择目标。

```csharp
using UsbSharp;
using UsbSharp.Discovery;

var matches = UsbDeviceEnumerator.Enumerate(vendorId: 0x34B7, productId: 0x6877);
if (matches.Count != 1)
{
    Console.WriteLine($"找到 {matches.Count} 个接口，需要选择一个设备。");
    foreach (var item in matches) Console.WriteLine(item.DevicePath);
    return;
}

await using var device = matches[0].Open();
var input = device.QueryEndpoints().Single(e => e.PipeId == 0x83 && e.IsIn &&
    e.TransferType == UsbTransferType.Bulk);
byte[] buffer = new byte[512];
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
int count = await device.ReadAsync(input, buffer, timeout.Token);
Console.WriteLine(Convert.ToHexString(buffer.AsSpan(0, count)));
```

已知厂商接口类 GUID 时，使用 `UsbDeviceEnumerator.Enumerate(guid)`。如果端点位于关联接口，用 `device.GetAssociatedInterface(0).QueryEndpoints()` 查询。向 OUT 端点发送数据用 `await device.WriteAsync(output, data, token)`，返回值是实际写入的字节数。单笔读写任务结束后才能复用其缓冲区。

## 识别同型号设备

打开候选接口后，可以读取设备声明的序列号。没有序列号时，`info.ReadLocationPaths()` 可返回 Windows 报告的物理位置路径。设备换口后，位置路径可能改变。

```csharp
var id = device.ReadDeviceDescriptor();
if (id.SerialNumberIndex != 0)
{
    ushort language = device.ReadSupportedLanguageIds()[0];
    Console.WriteLine(device.ReadStringDescriptor(id.SerialNumberIndex, language));
}
```

使用 `ControlReadAsync` 或 `ControlWriteAsync` 可通过 EP0 执行标准、类和厂商请求。`ReadActiveConfiguration()` 返回当前配置的接口和端点树。需要跟踪某个型号时，使用 `UsbDeviceWatcher.WatchAsync(vendorId, productId, token)`。[更多用法与能力对照](docs/原生libusb-API能力对照.md)

## 持续接收数据

需要不断消费同一 IN 端点的数据时，创建一个读取会话。`depth` 指定同时预读的块数，可选 1 到 4。每块最多 `blockSize` 字节，全部块合计最多 64 MiB。以下示例将有效字节依次写入目标流。

```csharp
static async Task CopyInputAsync(UsbDevice device, UsbEndpoint input,
    Stream destination, CancellationToken stop)
{
    await using var reader = device.OpenReadSession(input, blockSize: 4096, depth: 4);
    while (true)
    {
        using var block = await reader.ReadAsync(stop);
        await destination.WriteAsync(block.Data, stop);
    }
}
```

`block.Data` 可以跨 `await` 使用，`using` 结束时归还该块。如果需要长期保留内容，在归还前复制。所有块都被应用持有时，预读会等到有块归还。取消 `ReadAsync` 只取消本次领取，退出 `await using` 会停止并排空读取会话。

设备重新插入后，重新打开并查询端点。需要监听到达与移除时，可使用 `UsbDeviceWatcher.WatchAsync`。原生传输异常可通过 `UsbException.NativeErrorCode` 和 `PipeId` 定位。[API 使用说明](docs/公开API.md) · [控制传输、热插拔与回环示例](samples/UsbSharp.Console)

## 性能基线

在 Windows x64、.NET 11、DM-USB2CANFD-S（固件 AUS 2.0.3）上，用 `0.1.0-preview.3` 本地包连续发送 `GET_VERSION`。每次查询含一笔 Bulk OUT 和一笔 Bulk IN，校验完整应答。下表取每种配置 3 次热态测量的中位数，每次 2,048 次查询。

| 读取方式 | 预读深度 | 查询/秒 | 托管分配 B/次查询 | CPU ms/万次查询 | 读等待 P99（ms） |
| --- | ---: | ---: | ---: | ---: | ---: |
| `device.ReadAsync` | 1 | 7,484 | 672.9 | 2,289 | 0.029 |
| `reader.ReadAsync` | 1 | 6,623 | 529.1 | 2,213 | 0.027 |
| `device.ReadAsync` | 4 | 6,856 | 673.9 | 1,831 | 0.067 |
| `reader.ReadAsync` | 4 | 6,593 | 529.4 | 1,907 | 0.069 |

在这组短报文查询中，持续读取每次约少分配 144 B，单笔读取的吞吐更高。分配含发送、接收、校验和归还，读等待从写任务返回计到应用取得应答。完整往返 P99、首次和热态排空时间见[测量说明及逐轮数据](benchmarks/experiments/public-read-session/README.md)。

CAN FD 外部回环的历史对照使用 64 字节帧、5 Mbit/s 数据段和深度 4。UsbSharp 单笔异步路径为 **6,874 帧/秒、585 B/笔 USB 传输**，LibUsbDotNet 为 **6,876 帧/秒、718 B/笔**。两者使用相同的组包和校验循环，数值取各 6 个十秒窗口的中位数。[CAN FD 对照条件和原始记录](benchmarks/experiments/libusbdotnet/README.md)

普通 `ReadAsync` / `WriteAsync` 支持可选的 Windows 线程池 I/O 完成方式。USB2CANFD-S 深度 4、零自旋和相同 `Task.WhenAny` 调用方的 12 组配对中，CPU 效率为 LibUsbDotNet 的 **2.177 倍**（中位数）。[启用方式](docs/公开API.md) · [普通管道验收和逐窗记录](benchmarks/experiments/public-pipe-iocp/README.md)

## 平台与项目

Windows x64 和 x86 均通过自动化回归。上述板卡性能在 x64 上实测。当前预览包支持 Bulk 和 Interrupt 端点读写，控制传输提供同步和异步接口。[版本变更](CHANGELOG.md) · [持续读取 API 规范](docs/阶段10-API规范.md)

本项目由 Codex 辅助开发，采用 [MIT 许可证](LICENSE)。
