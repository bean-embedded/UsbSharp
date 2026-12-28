using System;
using System.Collections.Generic;
using System.Text;

#if WINDOWS
namespace UsbSharp.Discovery
#else
namespace UsbSharp.WinUsb.Discovery
#endif
{
    using System.Runtime.InteropServices;
    using UsbSharp.Interop;

    /// <summary>枚举指定设备接口类当前存在的接口路径。</summary>
#if WINDOWS
    public static class UsbDeviceEnumerator
#else
    internal static class UsbDeviceEnumerator
#endif
    {
        // Windows 的通用 WinUSB 设备接口类及 propkey.h 的 PKEY_DeviceInterface_WinUsb_Usb{Vendor,Product}Id。
        internal static readonly Guid WinUsbInterfaceClass = new("dee824ef-729b-4a0e-9c14-b7117d33a817");
        private static readonly Guid WinUsbPropertySet = new("95e127b5-79cc-4e83-9c9e-8422187b3e0e");
        private static readonly DevPropKey VendorIdKey = new(WinUsbPropertySet, 2);
        private static readonly DevPropKey ProductIdKey = new(WinUsbPropertySet, 3);

        internal delegate bool GetUInt16Property(nint set, ref SpDeviceInterfaceData data,
            in DevPropKey key, out uint type, out ushort value, uint capacity, out uint required, uint flags);
        internal delegate nint GetDeviceInfoSet(in Guid classGuid, string? enumerator,
            nint parent, uint flags);
        internal delegate bool EnumerateInterface(nint set, nint device, in Guid classGuid,
            uint index, ref SpDeviceInterfaceData data);
        internal delegate bool GetInterfaceDetail(nint set, ref SpDeviceInterfaceData data,
            nint detail, uint detailSize, out uint required, nint deviceInfo);

        /// <summary>返回去重后的设备信息快照。参数是设备接口类 GUID。</summary>
        /// <remarks>枚举期间设备消失会报告原生错误，调用方可以重新枚举。</remarks>
        public static IReadOnlyList<UsbDeviceInfo> Enumerate(Guid interfaceClassGuid)
            => EnumeratePresent(interfaceClassGuid, null);

        /// <summary>枚举同时匹配 USB 厂商 ID 和产品 ID 的当前 WinUSB 设备接口。</summary>
        /// <remarks>无需指定自定义接口类 GUID。每个匹配的接口路径各返回一项，无匹配时返回空快照。
        /// 返回的 InterfaceClassGuid 是通用 WinUSB 接口类；枚举期间设备消失时可重新枚举。</remarks>
        public static IReadOnlyList<UsbDeviceInfo> Enumerate(ushort vendorId, ushort productId)
            => EnumeratePresent(WinUsbInterfaceClass, (vendorId, productId));

        private static IReadOnlyList<UsbDeviceInfo> EnumeratePresent(Guid interfaceClassGuid,
            (ushort Vendor, ushort Product)? ids)
        {
            return EnumerateCore(interfaceClassGuid,
                SetupApiNative.SetupDiGetClassDevs,
                SetupApiNative.SetupDiEnumDeviceInterfaces,
                SetupApiNative.SetupDiGetDeviceInterfaceDetail,
                SetupApiNative.SetupDiDestroyDeviceInfoList, ids);
        }

        internal static IReadOnlyList<UsbDeviceInfo> EnumerateCore(Guid interfaceClassGuid,
            GetDeviceInfoSet getSet, EnumerateInterface enumerate,
            GetInterfaceDetail getDetail, Func<nint, bool> destroySet,
            (ushort Vendor, ushort Product)? ids = null, GetUInt16Property? getProperty = null)
        {
            nint set = getSet(in interfaceClassGuid, null, 0,
                NativeConstants.DIGCF_PRESENT | NativeConstants.DIGCF_DEVICEINTERFACE);
            if (set == -1)
                throw new UsbException("SetupDiGetClassDevsW", Marshal.GetLastPInvokeError());

            try
            {
                var devices = new Dictionary<string, UsbDeviceInfo>(StringComparer.OrdinalIgnoreCase);
                for (uint index = 0; ; index++)
                {
                    var data = new SpDeviceInterfaceData
                    {
                        Size = (uint)Marshal.SizeOf<SpDeviceInterfaceData>()
                    };
                    if (!enumerate(set, 0, in interfaceClassGuid, index, ref data))
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error == NativeConstants.ERROR_NO_MORE_ITEMS)
                            break;
                        throw new UsbException("SetupDiEnumDeviceInterfaces", error);
                    }

                    if (ids is { } match)
                    {
                        getProperty ??= SetupApiNative.GetInterfaceUInt16Property;
                        if (!MatchesId(set, ref data, VendorIdKey, match.Vendor, getProperty) ||
                            !MatchesId(set, ref data, ProductIdKey, match.Product, getProperty))
                            continue;
                    }

                    bool probe = getDetail(set, ref data, 0, 0, out uint required, 0);
                    int probeError = probe ? 0 : Marshal.GetLastPInvokeError();
                    if (!probe && probeError != NativeConstants.ERROR_INSUFFICIENT_BUFFER)
                        throw new UsbException("SetupDiGetDeviceInterfaceDetailW (length)", probeError);
                    if (probe || required < (IntPtr.Size == 8 ? 8u : 6u) || (required & 1) != 0)
                        throw new InvalidDataException("SetupAPI 返回了无效的路径缓冲区长度。");

                    nint detail = Marshal.AllocHGlobal(checked((int)required));
                    try
                    {
                        // W 结构的 cbSize：x64=8、x86=6；路径起点在两个架构上都是 +4。
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        if (!getDetail(set, ref data, detail, required, out uint actualRequired, 0))
                            throw new UsbException("SetupDiGetDeviceInterfaceDetailW", Marshal.GetLastPInvokeError());
                        if (actualRequired > required)
                            throw new InvalidDataException("SetupAPI 返回的路径长度超过已分配的缓冲区。");

                        string path = ReadDevicePath(detail, actualRequired);
                        devices.TryAdd(path, new UsbDeviceInfo(path, interfaceClassGuid));
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }

                return Array.AsReadOnly(devices.Values
                    .OrderBy(device => device.DevicePath, StringComparer.OrdinalIgnoreCase).ToArray());
            }
            finally
            {
                destroySet(set);
            }
        }

        // 到达只查询通知携带的路径。极短暂的接口可能在读取属性前已经移除。
        internal static bool MatchesWinUsbArrival(string path, ushort vendorId, ushort productId)
        {
            nint set = SetupApiNative.SetupDiCreateDeviceInfoList(0, 0);
            if (set == -1) throw new UsbException("SetupDiCreateDeviceInfoList", Marshal.GetLastPInvokeError());
            try
            {
                var data = new SpDeviceInterfaceData { Size = (uint)Marshal.SizeOf<SpDeviceInterfaceData>() };
                if (!SetupApiNative.SetupDiOpenDeviceInterfaceW(set, path, 0, ref data))
                    throw new UsbException("SetupDiOpenDeviceInterfaceW", Marshal.GetLastPInvokeError());
                return data.InterfaceClassGuid == WinUsbInterfaceClass &&
                    MatchesId(set, ref data, VendorIdKey, vendorId, SetupApiNative.GetInterfaceUInt16Property) &&
                    MatchesId(set, ref data, ProductIdKey, productId, SetupApiNative.GetInterfaceUInt16Property);
            }
            catch (UsbException ex) when (ex.NativeErrorCode is 2 or 1167 or 1168 or 433 or unchecked((int)0xe0000225))
            {
                return false;
            }
            finally { SetupApiNative.SetupDiDestroyDeviceInfoList(set); }
        }

        private static bool MatchesId(nint set, ref SpDeviceInterfaceData data, in DevPropKey key,
            ushort expected, GetUInt16Property getProperty)
        {
            if (!getProperty(set, ref data, in key, out uint type, out ushort value, sizeof(ushort), out uint required, 0))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == NativeConstants.ERROR_NOT_FOUND) return false; // 该接口未提供此属性。
                throw new UsbException("SetupDiGetDeviceInterfacePropertyW", error);
            }
            const uint DevPropTypeUInt16 = 0x00000005; // devpropdef.h
            if (type != DevPropTypeUInt16 || required != sizeof(ushort))
                throw new InvalidDataException("WinUSB 接口的 USB ID 属性应为两个字节的 UINT16。");
            return value == expected;
        }

        private static string ReadDevicePath(nint detail, uint byteLength)
        {
            if (byteLength < 6 || (byteLength & 1) != 0)
                throw new InvalidDataException("SetupAPI 返回了无效的 Unicode 路径长度。");

            int length = checked((int)byteLength);
            for (int offset = 4; offset < length; offset += 2)
            {
                if (Marshal.ReadInt16(detail, offset) != 0)
                    continue;
                if (offset == 4)
                    throw new InvalidDataException("SetupAPI 返回的设备路径为空。");
                return Marshal.PtrToStringUni(detail + 4, (offset - 4) / 2)!;
            }

            throw new InvalidDataException("SetupAPI 返回的设备路径缺少终止符。");
        }
    }
}
