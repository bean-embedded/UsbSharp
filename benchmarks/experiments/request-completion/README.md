# 正式异步请求的完成源分配

在 `b07c708`、AUS 2.0.3、数据 IN 深度 4 下，分别对两个独立的 8 秒传输窗口采集了分配栈和 CPU 栈。校验计数、分配类型与函数自身采样权重保存在 [profile.json](profile.json)。

17.55 MB 分配采样中，请求对象 `PipeSubmission` 占 42.4%，返回的 `Task<int>` 占 12.7%，独立 `TaskCompletionSource<int>` 占 3.0%。基准的完成竞争任务与 `Task[]` 分别占 12.7% 和 12.1%。`CompleteWaitThreadPoolWorkItem` 占 6.0%。`OVERLAPPED` 由 `NativeMemory` 分配，每笔请求仍执行 Pin 和 Unpin。GC 分配事件只能统计托管字节。dotTrace 的 ThreadCycleTime 自身权重有 80.1% 落在低层线程池等待相关帧，`WaitAnyMultiple` 占 4.9%。调用栈中的等待边界同时包含唤醒和调度，现有采样无法分摊单次固定、原生分配或取消回调的 CPU 成本。

候选 `e744986` 让库内的请求对象直接继承 `TaskCompletionSource<int>`，构造时仍指定异步续体。基准循环和 LibUsbDotNet 适配器与基线相同。每个深度交替运行四组，每个进程连续重开两次，测量窗口为 4 秒。表内分配、CPU、吞吐和 RX P99 取进程第二轮的中位数。首次和后续排空各有四个样本。32 轮主机、固件计数与配置恢复全部核对通过。CPU 的差异随深度变化，本次采用的收益指标是每笔分配。[逐轮记录](pairs.jsonl)

| IN 深度 | 构建 | B/笔 | CPU ms/4s | 帧/s | RX P99 ms | 首次排空 ms | 后续排空 ms |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | baseline | 584.634 | 1796.875 | 6866.593 | 0.813 | 5.895 | 0.256 |
| 1 | perf | 560.646 | 1968.750 | 6891.690 | 0.808 | 5.321 | 0.331 |
| 4 | baseline | 585.370 | 1828.125 | 6874.599 | 3.038 | 5.812 | 0.330 |
| 4 | perf | 561.545 | 1718.750 | 6876.732 | 3.039 | 5.134 | 0.312 |

用 .NET 11 x64 编译 `benchmarks/UsbSharp.LibUsbDotNetComparison`。从两个检出交替执行 `dotnet <比较程序.dll> usbsharp 4 2 --read-depth 1` 和深度 4。采样时用 `dotnet-trace collect --profile gc-verbose --providers UsbSharp-Benchmark --output base.nettrace -- dotnet <比较程序.dll> usbsharp 8 --read-depth 4`，再运行 `dotnet run --file scripts/report-event-profile.cs -- base.nettrace --types`。CPU 采样构建使用 `-p:UsbSharpCpuProfile=true`，dotTrace 使用 `start --profiling-type=Sampling --time-measurement=ThreadCycleTime --use-api -- <比较程序.exe> usbsharp 8 --read-depth 4`。每轮窗口有独立起止标记。

另做七轮会话重开，在关闭后取样。排除首轮后，尾三轮与头三轮的进程句柄中位数相差 1，私有内存相差 397,312 B。短期样本反映该进程整体资源变化。[关闭后取样](closed-resources.jsonl)
