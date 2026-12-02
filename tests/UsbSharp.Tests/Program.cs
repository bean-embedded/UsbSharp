using System.Runtime.InteropServices;

if (!OperatingSystem.IsWindows())
{
    Console.Error.WriteLine("本测试程序需要 Windows。");
    return 2;
}

if (args is ["--usb2canfd-benchmark"] or ["--usb2canfd-stream"])
{
    await BulkInBenchmarkTests.CheckBoardAsync(args[0] == "--usb2canfd-stream");
    return 0;
}

var tests = NativeTests.Cases.Concat(DiscoveryTests.Cases).Concat(DeviceTests.Cases)
    .Concat(EndpointTests.Cases).Concat(DescriptorTests.Cases)
    .Concat(ControlTransferTests.Cases).Concat(PipeTransferTests.Cases)
    .Concat(OverlappedRequestTests.Cases).Concat(EventCompletionTests.Cases)
    .Concat(DeviceLifetimeTests.Cases).Concat(AssociatedInterfaceTests.Cases)
    .Concat(Usb2CanFdProtocolTests.Cases).Concat(DeviceWatcherTests.Cases)
    .Concat(BulkInBenchmarkTests.Cases).Concat(CanLoopbackTests.Cases).Concat(PooledBulkReaderTests.Cases).ToArray();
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
