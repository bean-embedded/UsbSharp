using System;
using System.Collections.Generic;
using System.Text;

namespace UsbSharp.Interop
{
    internal class NativeConstants
    {
        // Windows SDK 的 WinError.h 错误码。使用官方名称，方便直接查文档。
        internal const int ERROR_SEM_TIMEOUT = 121;         // 驱动传输超时。
        internal const int ERROR_IO_PENDING = 997;          // 已提交，尚未完成。
        internal const int ERROR_IO_INCOMPLETE = 996;       // 非阻塞查询时，结果尚未就绪。
        internal const int ERROR_OPERATION_ABORTED = 995;   // 原生 I/O 被中止。
        internal const int ERROR_NOT_FOUND = 1168;          // 具体对象依 API 而定；不专指设备。
        internal const int ERROR_NO_MORE_ITEMS = 259;       // 枚举已经结束。
        internal const int ERROR_INSUFFICIENT_BUFFER = 122; // 缓冲区不足；长度探测时可预期。

        // CreateFileW 参数：按位或 | 可以组合同一组中的多个选项。
        internal const uint GENERIC_READ = 0x80000000;
        internal const uint GENERIC_WRITE = 0x40000000;
        internal const uint FILE_SHARE_READ = 0x00000001;
        internal const uint FILE_SHARE_WRITE = 0x00000002;
        internal const uint OPEN_EXISTING = 3;
        internal const uint FILE_FLAG_OVERLAPPED = 0x40000000;

        // SetupDiGetClassDevs 的筛选标志：只看当前存在的指定设备接口类。
        internal const uint DIGCF_PRESENT = 0x00000002;
        internal const uint DIGCF_DEVICEINTERFACE = 0x00000010;

        // Windows SDK winusbio.h 中的管道策略编号。
        internal const uint PIPE_TRANSFER_TIMEOUT = 3;
        internal const uint MAXIMUM_TRANSFER_SIZE = 8;
    }
}
