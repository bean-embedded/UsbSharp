using System.Runtime.InteropServices;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("本测试程序需要 Windows。");
    return 2;
}

if (args is ["--usb2canfd-pipe-port-cancel"] or ["--usb2canfd-pipe-port-length-cancel"] or ["--usb2canfd-pipe-port-storage-cancel"] or ["--usb2canfd-pipe-port-workers-cancel"])
{
    await BoardLifetimeTests.CheckDeviceCompletionWaitAsync(completionPort: true, packetLengths: args[0] != "--usb2canfd-pipe-port-cancel",
        reuseStorage: args[0].Contains("-storage-"), systemWorkers: args[0].Contains("-workers-"));
    return 0;
}

if (args is ["--usb2canfd-device-wait-cancel"])
{
    await BoardLifetimeTests.CheckDeviceCompletionWaitAsync();
    return 0;
}

if (args is ["--usb2canfd-timeout-progress"])
{
    await BoardTimeoutProgress.RunAsync();
    return 0;
}

if (args is ["--usb2canfd-benchmark"] or ["--usb2canfd-stream"])
{
    await BulkInBenchmarkTests.CheckBoardAsync(args[0] == "--usb2canfd-stream");
    return 0;
}

if (args.Length > 0 && args[0] == "--usb2canfd-lifetime")
{
    int reopenDelayMs = 0;
    if (args.Length > 2 || (args.Length == 2 && (!int.TryParse(args[1], out reopenDelayMs) || reopenDelayMs is < 0 or > 1000)))
    {
        Console.Error.WriteLine("用法：--usb2canfd-lifetime [重开间隔毫秒 0～1000，默认 0]");
        return 2;
    }
    try { await BoardLifetimeTests.RunAsync(reopenDelayMs); return 0; }
    catch (Exception error) { Console.Error.WriteLine($"FAIL USB2CANFD: {error}"); return 1; }
}

if (args.Length > 0 && args[0] == "--usb2canfd-reopen")
{
    if (args.Length is < 3 or > 4 || (args.Length == 4 && args[3] != "trace") || args[1] is not ("native" or "idle" or "pending") ||
        !int.TryParse(args[2], out int rounds) || rounds is < 1 or > 100_000)
    {
        Console.Error.WriteLine("用法：--usb2canfd-reopen <native|idle|pending> <轮数 1～100000> [trace]");
        return 2;
    }
    return await BoardReopenTests.RunAsync(args[1], rounds, args.Length == 4);
}

if (args is ["--usb2canfd-read-session", "registered" or "batch", _, ..] &&
    (args.Length == 3 || args is [_, _, _, "query-fault"]) && int.TryParse(args[2], out int reopenCount) && reopenCount > 0)
{
    await ReadSessionTests.ReopenAsync(args[1] == "batch", reopenCount, queryFault: args.Length == 4);
    return 0;
}

var tests = NativeTests.Cases.Concat(DiscoveryTests.Cases).Concat(DeviceTests.Cases)
    .Concat(EndpointTests.Cases).Concat(DescriptorTests.Cases)
    .Concat(ControlTransferTests.Cases).Concat(PipeTransferTests.Cases)
    .Concat(OverlappedRequestTests.Cases).Concat(EventCompletionTests.Cases)
    .Concat(DeviceLifetimeTests.Cases).Concat(AssociatedInterfaceTests.Cases)
    .Concat(Usb2CanFdProtocolTests.Cases).Concat(DeviceWatcherTests.Cases)
    .Concat(BulkInBenchmarkTests.Cases).Concat(CanLoopbackTests.Cases).Concat(PooledBulkReaderTests.Cases).Concat(ReadSessionTests.Cases).Concat(MultiEndpointTests.Cases).Concat(PublicReaderTests.Cases).Concat(CapabilityTests.Cases).ToArray();
int failures = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception error)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {error}");
    }
}

Console.WriteLine($"RESULT {tests.Length - failures}/{tests.Length}; {RuntimeInformation.ProcessArchitecture}; {RuntimeInformation.FrameworkDescription}");
return failures == 0 ? 0 : 1;

internal static class Check
{
    internal static unsafe bool RawIoDisabled(nint handle, byte pipe, uint policy, ref uint length, void* value)
    {
        Equal(7u, policy);
        Equal(1u, length);
        *(byte*)value = 0;
        return true;
    }

    internal static void True(bool condition, string message = "条件不成立。")
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"预期 {expected}，实际 {actual}。");
    }

    internal static T Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T error) { return error; }
        throw new InvalidOperationException($"预期抛出 {typeof(T).Name}。");
    }
}
