# 版本变更

## 0.2.0-preview.1

新增 `net11.0` 通用资产，运行时选择 Windows WinUSB 或 Linux x64 usbfs。保留 `net11.0-windows` 原有 API。两端共享 `UsbDiscovery.Find`、`UsbDeviceMatch.Open` 和按接口号声明的 `UsbClaimedInterface`。支持运行中切换设置、异步控制与管道传输、独立取消、切片和自定义内存。异常保留原生来源、原始错误码及可确认的进度。[使用说明](docs/公开API.md)

## 0.1.0-preview.5

普通 `ReadAsync` / `WriteAsync` 支持可选的 Windows IOCP 后端。在打开设备前设置 `UsbSharp.WinUsb.UseThreadPoolIo` 即可启用。数组和数组切片的读写按端点复用请求状态，每笔调用保留独立的 `Task<int>` 和取消身份。应用等待原始 Task 结束后即可复用缓冲区。[使用说明](docs/公开API.md#普通异步管道的-windows-线程池完成方式) · [真机测量](benchmarks/experiments/public-pipe-iocp/request-state/README.md)

项目采用 [MIT 许可证](LICENSE)，NuGet 包声明 `MIT` 并附许可证全文。

## 0.1.0-preview.4

支持 Unicode 设备字符串、配置描述符树、BOS 能力、连接速率与 Windows 位置路径。设备和关联接口提供可取消的异步控制传输。型号监听可按 VID/PID 过滤。管道读写新增带可选完成字节数的结果 API。[能力与验收范围](docs/原生libusb-API能力对照.md)

## 0.1.0-preview.3

新增 `UsbDevice.OpenReadSession(UsbEndpoint, int blockSize, int depth)`、`UsbReadSession.ReadAsync(CancellationToken)`、`UsbReadSession.DisposeAsync()` 和 `UsbReadBlock.Data` / `Dispose()`。适用于 Bulk / Interrupt IN，可按提交顺序领取并跨 `await` 使用数据块。使用持续读取的管道独占至会话排空。包内附 XML 帮助。[签名及行为契约](docs/阶段10-API规范.md)

Windows x64 / x86 通过无硬件回归，Windows x64 已在 USB2CANFD 上验证。四笔读取中物理拔插仍在阶段 09 的待测清单中。预览包由仓库本地构建，稳定版的许可证与发布元数据待定。

## 0.1.0-preview.2

支持按 VID/PID 枚举 WinUSB 接口。使用单笔读取的应用可将 `PackageReference` 固定为 `0.1.0-preview.2` 回退，包可从该版本的合并提交 `a258149` 构建。
