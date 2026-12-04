param(
    [string]$BaseRunner,
    [string]$CandidateRunner,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../../..").Path
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $dest) { throw '请选择新的 ZIP 报告名。' }
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('UsbSharp-out-' + [guid]::NewGuid().ToString('N')))).FullName
$raw = (New-Item -ItemType Directory -Path (Join-Path $work 'raw')).FullName
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
function Insert-Probe($file, $old, $new) {
    $text = (Get-Content -Raw -Encoding utf8 -LiteralPath $file).Replace("`r`n", "`n")
    if ($text.IndexOf($old) -lt 0 -or $text.IndexOf($old) -ne $text.LastIndexOf($old)) { throw "计时位置不唯一：$old" }
    $text.Replace($old, $new) | Set-Content $file -Encoding utf8 -NoNewline
}
if ([bool]$BaseRunner -ne [bool]$CandidateRunner) { throw '复用原有程序时，请同时指定基线和候选。' }
$runners = @{}
if ($BaseRunner) { $runners = @{bp=(Resolve-Path $BaseRunner).Path; cp=(Resolve-Path $CandidateRunner).Path} }
foreach ($build in 'b','c') {
    $rev = if ($build -eq 'b') { '4db59ce' } else { 'd23d2a3' }
    $archive = Join-Path $work "$build.zip"
    git -C $root archive --format=zip -o $archive $rev -- src/UsbSharp/UsbSharp global.json samples/UsbSharp.Console/Usb2CanFdProtocol.cs benchmarks/experiments/public-read-session/Program.cs
    if ($LASTEXITCODE) { throw '导出源码失败。' }
    $copy = Join-Path $work $build
    Expand-Archive -LiteralPath $archive -DestinationPath $copy
    $lib = Join-Path $copy 'src/UsbSharp/UsbSharp'
    if (!$BaseRunner) {
        # 先构建干净的库，两个无插桩组共用同一份调用方程序。
        $plain = Join-Path $work "${build}-plain"
        if ($build -eq 'b') {
            $client = (New-Item -ItemType Directory -Path "$copy/plain-consumer").FullName
            Copy-Item "$copy/benchmarks/experiments/public-read-session/Program.cs","$copy/samples/UsbSharp.Console/Usb2CanFdProtocol.cs" $client
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><ProjectReference Include="../src/UsbSharp/UsbSharp/UsbSharp.csproj" /></ItemGroup>
</Project>
"@ | Set-Content "$client/Queries.csproj" -Encoding utf8
            & $cli build "$client/Queries.csproj" -c Release -o $plain -warnaserror --nologo -v:q
        } else {
            Copy-Item -Recurse "$work/b-plain" $plain
            & $cli build "$lib/UsbSharp.csproj" -c Release -o $plain -warnaserror --nologo -v:q
        }
        if ($LASTEXITCODE) { throw '无插桩构建失败。' }
        $runners["${build}p"] = "$plain/Queries.dll"
    }
    Copy-Item "$PSScriptRoot/OutSample.cs" "$lib/Transfers"
    $site = 'error = submitted ? 0 : Marshal.GetLastPInvokeError();'
    Insert-Probe "$lib/UsbDevice.cs" $site "$site`n                    OutSample.Submitted(this, pipeId, submitted, error);"
    $request = "$lib/Transfers/OverlappedRequest.cs"
    $site = 'Exception? failure = !success'
    Insert-Probe $request $site "OutSample.Confirmed(this);`n            $site"
    Insert-Probe $request 'else if (failure is null) SetResult((int)count);' 'else if (failure is null) { OutSample.Publishing(this); SetResult((int)count); }'
    $app = (New-Item -ItemType Directory -Path "$copy/consumer").FullName
    Copy-Item "$copy/benchmarks/experiments/public-read-session/Program.cs","$copy/samples/UsbSharp.Console/Usb2CanFdProtocol.cs" $app
    $main = "$app/Program.cs"
    $site = 'var waitTicks = new long[exchanges];'
    Insert-Probe $main $site "var selected = UsbSharp.Transfers.OutSample.Select(int.Parse(Environment.GetEnvironmentVariable(`"USB_OUT_PAIR`")!), round, exchanges);`n    $site"
    $site = 'long begin = Stopwatch.GetTimestamp();'
    Insert-Probe $main $site "var sample = selected[validated];`n            if (sample is not null) Volatile.Write(ref UsbSharp.Transfers.OutSample.Active, sample);`n            $site"
    $site = 'long readBegin = Stopwatch.GetTimestamp();'
    Insert-Probe $main $site "$site`n            sample?.Resumed(begin, readBegin);"
    $site = 'Array.Sort(waitTicks);'
    Insert-Probe $main $site "UsbSharp.Transfers.OutSample.Save(selected, roundTripTicks, round);`n            $site"
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework><AssemblyName>UsbSharp.Tests</AssemblyName><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><ProjectReference Include="../src/UsbSharp/UsbSharp/UsbSharp.csproj" /></ItemGroup>
</Project>
"@ | Set-Content "$app/Diagnostics.csproj" -Encoding utf8
    & $cli build "$app/Diagnostics.csproj" -c Release -warnaserror --nologo -v:q
    if ($LASTEXITCODE) { throw '计时构建失败。' }
    $runners["${build}s"] = "$app/bin/Release/net11.0-windows/UsbSharp.Tests.dll"
}
$positions = 'bp,cs,bs,cp','cs,cp,bp,bs','cp,bs,cs,bp','bs,bp,cp,cs'
$manifest = @{frequency=[Diagnostics.Stopwatch]::Frequency; runner=@{}; sdk=(& $cli --version); os=[Environment]::OSVersion.VersionString}
foreach($arm in $runners.Keys){$manifest.runner[$arm]=(Get-FileHash $runners[$arm]).Hash}
if ($manifest.runner.bp -ne $manifest.runner.cp) { throw '两个无插桩组必须使用相同的调用方程序。' }
$manifest | ConvertTo-Json | Set-Content "$raw/manifest.json" -Encoding utf8
$priorPair = $env:USB_OUT_PAIR
$priorReport = $env:USB_OUT_REPORT
try {
    for ($pair=1; $pair -le 24; $pair++) {
        $order = $positions[($pair-1)%4].Split(',')
        for ($position=0; $position -lt $order.Count; $position++) {
            $arm = $order[$position]
            $env:USB_OUT_PAIR = "$pair"
            if ($arm.EndsWith('s')) { $env:USB_OUT_REPORT = (New-Item -ItemType Directory -Path "$raw/$pair-$arm").FullName }
            $utc = [DateTimeOffset]::UtcNow
            $lines = @(& $cli $runners[$arm] session 1)
            if ($LASTEXITCODE -or $lines.Count -ne 2) { throw "第 $pair 组 $arm 验证失败。" }
            for ($i=0; $i -lt 2; $i++) {
                $result = $lines[$i] | ConvertFrom-Json
                if ($result.round -ne $i+1 -or $result.validated -ne 2048 -or $result.mode -ne 'session' -or $result.depth -ne 1) { throw '窗口不完整。' }
                @{pair=$pair;position=$position+1;arm=$arm;utc=$utc;result=$result} | ConvertTo-Json -Compress -Depth 4 | Add-Content "$raw/windows.jsonl" -Encoding utf8
            }
        }
        Write-Output "第 $pair 组四种条件的窗口均已校验。"
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($raw, $dest)
} finally { $env:USB_OUT_PAIR = $priorPair; $env:USB_OUT_REPORT = $priorReport }
