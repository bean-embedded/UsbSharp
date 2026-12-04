using System;
using System.Collections.Generic;
using System.Text;

namespace UsbSharp
{
    /// <summary>Windows USB 操作返回的原生错误。</summary>
    public sealed class UsbException:IOException
    {
        internal int? ReportedReadBytes { get; init; }

        /// <summary>Win32 错误码。</summary>
        public int NativeErrorCode { get; }

        /// <summary>失败的原生操作名。</summary>
        public string Operation { get; }

        /// <summary>发生错误的端点地址，非管道操作时为空。</summary>
        public byte? PipeId { get; }

        /// <summary>保留原生操作名、错误码和可选端点地址。</summary>
        public UsbException(string operation, int error, byte? pipe = null) : base($"{operation} 失败，Win32={error}，Pipe={pipe?.ToString("X2")}", new System.ComponentModel.Win32Exception(error))
            => (Operation, NativeErrorCode, PipeId) = (operation, error, pipe);
    }
}
