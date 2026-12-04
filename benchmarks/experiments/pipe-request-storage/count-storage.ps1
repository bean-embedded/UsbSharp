param([Parameter(Mandatory)][string]$Revision, [Parameter(Mandatory)][string]$Report)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$commit = (git -C $root rev-parse --verify "$Revision^{commit}").Trim()
$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $path) { throw '请选择新的报告路径。' }
$work = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('UsbSharp-storage-' + [guid]::NewGuid().ToString('N')))
$archive = Join-Path $work 'src.zip'
git -C $root archive --format=zip -o $archive $commit -- global.json src/UsbSharp/UsbSharp samples/UsbSharp.Console benchmarks/UsbSharp.Benchmarks benchmarks/UsbSharp.LibUsbDotNetComparison
if ($LASTEXITCODE) { throw '导出待测源码失败。' }
Expand-Archive -LiteralPath $archive -DestinationPath $work
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
Push-Location $work
try {
    # 单独运行计数版，在原生分配点计数。
    foreach ($file in 'OverlappedRequest.cs', 'PipeEventPool.cs') {
        $source = Join-Path 'src/UsbSharp/UsbSharp/Transfers' $file
        $text = Get-Content -Raw -Encoding utf8 -LiteralPath $source
        $text.Replace('NativeMemory.Alloc', 'CountedStorage.Alloc').Replace('NativeMemory.Free(', 'CountedStorage.Free(') |
            Set-Content -Encoding utf8 -LiteralPath $source
    }
@"
using System.Runtime.InteropServices;
namespace UsbSharp.Transfers;
internal static unsafe class CountedStorage
{
    internal static long Allocations, Frees;
    internal static void* Alloc(nuint bytes) { var p = NativeMemory.Alloc(bytes); Interlocked.Increment(ref Allocations); return p; }
    internal static void* AllocZeroed(nuint bytes) { var p = NativeMemory.AllocZeroed(bytes); Interlocked.Increment(ref Allocations); return p; }
    internal static void Free(void* p) { if (p != null) Interlocked.Increment(ref Frees); NativeMemory.Free(p); }
}
"@ | Set-Content src/UsbSharp/UsbSharp/Transfers/CountedStorage.cs -Encoding utf8
    $loop = 'benchmarks/UsbSharp.Benchmarks/CanLoopbackStream.cs'
    $text = Get-Content -Raw -LiteralPath $loop -Encoding utf8
    $start = 'long allocationBaseline = GC.GetTotalAllocatedBytes(precise: true);'
    $end = 'allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationBaseline;'
    if (!$text.Contains($start) -or !$text.Contains($end)) { throw '未找到测量窗口。' }
    $snapshot = 'long alloc0 = Interlocked.Read(ref CountedStorage.Allocations), free0 = Interlocked.Read(ref CountedStorage.Frees);'
    $emit = 'Console.WriteLine($"STORAGE {Interlocked.Read(ref CountedStorage.Allocations)-alloc0} {Interlocked.Read(ref CountedStorage.Frees)-free0}");'
    ('using UsbSharp.Transfers;' + "`n" + $text.Replace($start, "$start`n            $snapshot").Replace($end, "$end`n                    $emit")) |
        Set-Content -LiteralPath $loop -Encoding utf8
    & $cli build benchmarks/UsbSharp.LibUsbDotNetComparison -c Release --nologo -v:q
    if ($LASTEXITCODE) { throw '计数版编译失败。' }
    foreach ($depth in 1,4) {
        $lines = @(& $cli benchmarks/UsbSharp.LibUsbDotNetComparison/bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll usbsharp 4 --read-depth $depth)
        if ($LASTEXITCODE) { throw ($lines -join [Environment]::NewLine) }
        $storage = @($lines | Where-Object { $_ -match '^STORAGE [0-9]+ [0-9]+$' })
        $result = @($lines | Where-Object { $_.StartsWith('{') } | ConvertFrom-Json)
        if ($storage.Count -ne 1 -or $result.Count -ne 1 -or $result[0].WindowTransfers -le 0 -or
            !($lines -like 'CAN0 原位定时及模式已读回*')) { throw '计数或板卡恢复记录不完整。' }
        $parts = $storage[0].Split(' ')
        [pscustomobject]@{ commit=$commit; depth=$depth; allocations=[long]$parts[1]; frees=[long]$parts[2];
            transfers=$result[0].WindowTransfers; verifiedFrames=$result[0].RxVerified } |
            ConvertTo-Json -Compress | Tee-Object -FilePath $path -Append
    }
} finally { Pop-Location }
