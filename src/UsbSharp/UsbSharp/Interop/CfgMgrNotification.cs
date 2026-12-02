using System.Runtime.InteropServices;
using UsbSharp.Discovery;

namespace UsbSharp.Interop;

// CM_Register_Notification 返回 CONFIGRET，成功值为 CR_SUCCESS (0)。
internal sealed class CfgMgrNotification : SafeHandle
{
    [StructLayout(LayoutKind.Explicit, Size = 416)]
    private struct Filter
    {
        // 4 个 DWORD + union。最长的成员为 WCHAR InstanceId[200]。
        [FieldOffset(0)] public uint Size;
        [FieldOffset(16)] public Guid ClassGuid;
        // 其余字段的零值选择 DEVICEINTERFACE，并按 ClassGuid 过滤。
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint Callback(nint notification, nint context, uint action, nint data, uint size);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Register_Notification(in Filter filter, nint context, Callback callback, out nint registration);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Unregister_Notification(nint registration);

    private static readonly Callback OnNotification = Receive;
    private GCHandle _context;
    private uint _unregisterError;
    private CfgMgrNotification() : base(0, ownsHandle: true) { }
    public override bool IsInvalid => handle == 0;

    internal static IDisposable Register(Guid interfaceClass, UsbNotificationQueue queue)
    {
        var registration = new CfgMgrNotification();
        var filter = new Filter { Size = (uint)Marshal.SizeOf<Filter>(), ClassGuid = interfaceClass };
        // 回调可能早于 Register 返回，在调用前就准备好其上下文。
        registration._context = GCHandle.Alloc(queue);
        try
        {
            uint result = CM_Register_Notification(in filter, GCHandle.ToIntPtr(registration._context), OnNotification, out nint value);
            if (result != 0)
                throw new IOException($"CM_Register_Notification 失败，CONFIGRET=0x{result:X}。");
            registration.SetHandle(value);
            return registration;
        }
        catch
        {
            registration._context.Free();
            registration.Dispose();
            throw;
        }
    }

    private static uint Receive(nint notification, nint context, uint action, nint data, uint size)
    {
        if (action is not (0 or 1)) return 0;
        var queue = (UsbNotificationQueue)GCHandle.FromIntPtr(context).Target!;
        try
        {
            string path = CopyPath(data, size);
            queue.Post(new(action == 0 ? NoticeKind.Arrival : NoticeKind.Removal, path));
        }
        catch (Exception)
        {
            // 不能让托管异常进入 Windows。路径无法解码时由消费者重建列表。
            queue.Post(UsbInterfaceNotice.Rescan);
        }
        return 0;
    }

    internal static unsafe string CopyPath(nint data, uint size)
    {
        // CM_NOTIFY_EVENT_DATA.DeviceInterface.SymbolicLink 紧跟 8 字节头部及 GUID。
        const int offset = 24;
        if (data == 0 || size < offset + 2 || size % 2 != 0 || Marshal.ReadInt32(data) != 0)
            throw new InvalidDataException("设备接口通知的数据头无效。");
        var chars = new ReadOnlySpan<char>((void*)(data + offset), checked((int)((size - offset) / 2)));
        int end = chars.IndexOf('\0');
        if (end <= 0) throw new InvalidDataException("设备接口通知的路径为空或缺少终止符。");
        return new string(chars[..end]);
    }

    protected override bool ReleaseHandle()
    {
        // Windows 在这里等待进行中的回调退出。只有成功注销后才能释放托管上下文。
        _unregisterError = CM_Unregister_Notification(handle);
        if (_unregisterError != 0) return false;
        _context.Free();
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && _unregisterError != 0)
            throw new IOException($"CM_Unregister_Notification 失败，CONFIGRET=0x{_unregisterError:X}。");
    }
}
