using System.Runtime.InteropServices;
using UsbSharp.Interop;

#if WINDOWS
namespace UsbSharp;
#else
namespace UsbSharp.WinUsb;
#endif

/// <summary>WinUSB 的一字节布尔管道策略。枚举值对应 Windows SDK 的策略编号。</summary>
#if WINDOWS
public enum UsbBooleanPipePolicy : uint
#else
internal enum UsbBooleanPipePolicy : uint
#endif
{
    /// <summary>整包写入后发送一个零长度包。</summary>
    ShortPacketTerminate = 1,
    /// <summary>传输出错后自动尝试清除管道的停顿状态。</summary>
    AutoClearStall = 2,
    /// <summary>允许在短包后继续读取。</summary>
    IgnoreShortPackets = 4,
    /// <summary>允许交付部分读取数据。</summary>
    AllowPartialReads = 5,
    /// <summary>丢弃超出当前读取缓冲区的剩余数据。</summary>
    AutoFlush = 6,
    /// <summary>启用满足最大包长约束的原始输入模式。</summary>
    RawIo = 7,
    /// <summary>从挂起恢复时复位管道。</summary>
    ResetPipeOnResume = 9
}

sealed partial class UsbDevice
{
    /// <summary>读取 Bulk 或 Interrupt 管道的布尔策略。</summary>
    public unsafe bool GetPipePolicy(UsbEndpoint endpoint, UsbBooleanPipePolicy policy)
        => GetBooleanPolicyCore(endpoint, policy, WinUsbNative.WinUsb_GetCurrentAlternateSetting, _getReadPolicy);

    /// <summary>设置空闲管道的布尔策略。策略支持的方向由 WinUSB 定义。</summary>
    public unsafe void SetPipePolicy(UsbEndpoint endpoint, UsbBooleanPipePolicy policy, bool enabled)
        => SetBooleanPolicyCore(endpoint, policy, enabled, WinUsbNative.WinUsb_GetCurrentAlternateSetting,
            WinUsbNative.WinUsb_SetPipePolicy);

    private static bool? PolicyDirection(UsbBooleanPipePolicy policy) => policy switch
    {
        UsbBooleanPipePolicy.ShortPacketTerminate => false,
        UsbBooleanPipePolicy.AutoClearStall or UsbBooleanPipePolicy.IgnoreShortPackets or
            UsbBooleanPipePolicy.AllowPartialReads or UsbBooleanPipePolicy.AutoFlush or UsbBooleanPipePolicy.RawIo => true,
        UsbBooleanPipePolicy.ResetPipeOnResume => null,
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    internal unsafe bool GetBooleanPolicyCore(UsbEndpoint endpoint, UsbBooleanPipePolicy policy,
        GetCurrentSetting current, GetPipePolicyNative get)
    {
        lock (_lifecycleSync)
        {
            var state = ValidatePipeEndpointLocked(endpoint, PolicyDirection(policy), current);
            return ReadPolicyValue<byte>(state.Handle, endpoint.PipeId, (uint)policy, get) != 0;
        }
    }

    internal unsafe void SetBooleanPolicyCore(UsbEndpoint endpoint, UsbBooleanPipePolicy policy, bool enabled,
        GetCurrentSetting current, SetPipePolicyNative set)
    {
        lock (_lifecycleSync)
        {
            var state = ValidatePipeEndpointLocked(endpoint, PolicyDirection(policy), current);
            state.CheckReader(endpoint.PipeId);
            lock (_requestSync)
            {
                if (state.ActivePipes.ContainsKey(endpoint.PipeId))
                    throw new InvalidOperationException("请等待该管道的传输收尾后再更改布尔策略。");
            }
            byte value = enabled ? (byte)1 : (byte)0;
            if (policy == UsbBooleanPipePolicy.RawIo) state.RawReadLimits.Remove(endpoint.PipeId);
            if (!set(state.Handle, endpoint.PipeId, (uint)policy, sizeof(byte), &value))
                throw new UsbException("WinUsb_SetPipePolicy", Marshal.GetLastPInvokeError(), endpoint.PipeId);
        }
    }

    private static unsafe T ReadPolicyValue<T>(nint handle, byte pipe, uint policy, GetPipePolicyNative get)
        where T : unmanaged
    {
        T value = default;
        uint expected = (uint)sizeof(T);
        uint length = expected;
        if (!get(handle, pipe, policy, ref length, &value))
            throw new UsbException("WinUsb_GetPipePolicy", Marshal.GetLastPInvokeError(), pipe);
        if (length != expected)
            throw new InvalidDataException($"管道策略 0x{policy:X2} 返回 {length} 字节，预期 {expected} 字节。");
        return value;
    }

    private void ValidateRawReadLocked(InterfaceState state, UsbEndpoint endpoint, int length)
    {
        // 每个设置、每条管道首次读取时向驱动确认。普通读取和 RAW_IO 都复用查询结果。
        byte pipe = endpoint.PipeId;
        if (!state.RawReadLimits.TryGetValue(pipe, out uint? limit))
        {
            if (ReadPolicyValue<byte>(state.Handle, pipe, (uint)UsbBooleanPipePolicy.RawIo, _getReadPolicy) != 0)
                limit = ReadPolicyValue<uint>(state.Handle, pipe, NativeConstants.MAXIMUM_TRANSFER_SIZE, _getReadPolicy);
            state.RawReadLimits.Add(pipe, limit);
        }
        if (limit.HasValue && ((uint)length > limit.Value || endpoint.MaximumPacketSize == 0 ||
            length % endpoint.MaximumPacketSize != 0))
            throw new ArgumentOutOfRangeException(nameof(length), length,
                $"RAW_IO 读取长度须为包长 {endpoint.MaximumPacketSize} 的整数倍，且最多为 {limit} 字节。");
    }
}
