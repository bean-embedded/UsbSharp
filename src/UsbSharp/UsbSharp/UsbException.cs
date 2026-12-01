using System;
using System.Collections.Generic;
using System.Text;

namespace UsbSharp
{
    public sealed class UsbException:IOException
    {
        public int NativeErrorCode { get; }

        public string Operation { get; }

        public byte? PipeId { get; }

        public UsbException(string operation, int error, byte? pipe = null) : base($"{operation} 失败，Win32={error}，Pipe={pipe?.ToString("X2")}", new System.ComponentModel.Win32Exception(error))
            => (Operation, NativeErrorCode, PipeId) = (operation, error, pipe);
    }
}
