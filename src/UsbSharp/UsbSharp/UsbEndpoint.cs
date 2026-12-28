using System;
using System.Collections.Generic;
using System.Text;

namespace UsbSharp
{
    /// <summary>USB 端点支持的传输类型。</summary>
    public enum UsbTransferType
    {
        /// <summary>控制传输。</summary>
        Control,
        /// <summary>等时传输。</summary>
        Isochronous,
        /// <summary>批量传输。</summary>
        Bulk,
        /// <summary>中断传输。</summary>
        Interrupt
    }

    /// <summary>一次查询得到的不可变端点信息，不持有设备句柄。</summary>
    public sealed class UsbEndpoint
    {
        internal UsbEndpoint(object sessionToken, byte interfaceNumber, byte alternateSettingIndex,
            byte alternateSetting, Interop.WinUsbPipeInformation information, byte? associatedIndex, long generation)
        {
            SessionToken = sessionToken;
            Generation = generation;
            InterfaceNumber = interfaceNumber;
            AssociatedInterfaceIndex = associatedIndex;
            AlternateSettingIndex = alternateSettingIndex;
            AlternateSetting = alternateSetting;
            PipeId = information.PipeId;
            MaximumPacketSize = information.MaximumPacketSize;
            Interval = information.Interval;
            TransferType = information.PipeType switch
            {
                Interop.UsbPipeType.Control => UsbTransferType.Control,
                Interop.UsbPipeType.Isochronous => UsbTransferType.Isochronous,
                Interop.UsbPipeType.Bulk => UsbTransferType.Bulk,
                Interop.UsbPipeType.Interrupt => UsbTransferType.Interrupt,
                _ => throw new InvalidDataException("WinUSB 返回了未知的管道类型。")
            };
        }

#if !WINDOWS
        internal Descriptors.UsbEndpointDescriptor? LinuxDescriptor { get; }

        internal UsbEndpoint(object sessionToken, byte number, byte setting, Descriptors.UsbEndpointDescriptor descriptor)
        {
            SessionToken = sessionToken;
            InterfaceNumber = number;
            AlternateSetting = setting;
            LinuxDescriptor = descriptor;
            PipeId = descriptor.Address;
            MaximumPacketSize = descriptor.MaxPacketSize;
            Interval = descriptor.Interval;
            TransferType = (UsbTransferType)(descriptor.Attributes & 3);
        }
#endif

        // 只保存会话标识；不引用 UsbDevice，避免元数据快照阻止设备终结和句柄释放。
        internal object SessionToken { get; }
        internal long Generation { get; }

        /// <summary>描述符中的 bInterfaceNumber。</summary>
        public byte InterfaceNumber { get; }

        /// <summary>关联接口的枚举索引。初始接口为 null。</summary>
#if WINDOWS
        public byte? AssociatedInterfaceIndex { get; }
#else
        internal byte? AssociatedInterfaceIndex { get; }
#endif

        /// <summary>用于本次查询的设置索引，0 表示第一个设置。</summary>
#if WINDOWS
        public byte AlternateSettingIndex { get; }
#else
        internal byte AlternateSettingIndex { get; }
#endif

        /// <summary>接口描述符中的 bAlternateSetting 值。</summary>
        public byte AlternateSetting { get; }

        /// <summary>端点地址，包含端点号和方向位；不是 QueryPipe 的枚举索引。</summary>
        public byte PipeId { get; }

        /// <summary>端点号，不含方向位。</summary>
        public byte Number => (byte)(PipeId & 0x0f);

        /// <summary>是否为从设备到主机的 IN 方向。</summary>
        public bool IsIn => (PipeId & 0x80) != 0;

        /// <summary>是否从主机发往设备。</summary>
        public bool IsOut => !IsIn;

        /// <summary>端点的传输类型。</summary>
        public UsbTransferType TransferType { get; }

        /// <summary>该端点描述的最大包长，单位为字节。</summary>
        public ushort MaximumPacketSize { get; }

        /// <summary>端点描述符返回的原始间隔值；不是统一的毫秒数。</summary>
        public byte Interval { get; }
    }
}
