param([Parameter(Mandatory)][string]$Report)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../..").Path
$reportPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $reportPath) { throw '请选择新的 zip 报告文件名。' }
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("UsbSharp-await-" + [guid]::NewGuid().ToString('N')))).FullName
$raw = (New-Item -ItemType Directory -Path (Join-Path $work 'timings')).FullName
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
function Replace-Once([string]$text, [string]$original, [string]$replacement) {
    if ($text.IndexOf($original) -lt 0 -or $text.IndexOf($original) -ne $text.LastIndexOf($original)) { throw "计时位置不唯一：$original" }
    return $text.Replace($original, $replacement)
}
foreach ($build in 'base','candidate') {
    $commit = if ($build -eq 'base') { '4db59ce' } else { 'd23d2a3' }
    $archive = Join-Path $work "$build.zip"
    git -C $root archive --format=zip -o $archive $commit -- src/UsbSharp/UsbSharp global.json samples/UsbSharp.Console/Usb2CanFdProtocol.cs
    if ($LASTEXITCODE) { throw '源码导出失败。' }
    $copy = Join-Path $work $build
    Expand-Archive -LiteralPath $archive -DestinationPath $copy
    $library = Join-Path $copy 'src/UsbSharp/UsbSharp'
    Copy-Item -LiteralPath "$PSScriptRoot/QueryTimes.cs" -Destination $library
    $session = Join-Path $library 'UsbReadSession.cs'
    $text = (Get-Content -Raw -LiteralPath $session -Encoding utf8).Replace("`r`n", "`n")
    $text = Replace-Once $text 'if (!_stopped && TryTake(out var block)) return new(block);' @"
if (!_stopped && TryTake(out var block)) {
                    var row = QueryTimes.Publishing(inline: true);
                    row.PublishEnd = Stopwatch.GetTimestamp();
                    return new(block);
                }
"@
    $publish = if ($build -eq 'base') { 'waiter.Source.SetResult(block);' } else { '_source.SetResult(block);' }
    $text = Replace-Once $text $publish ("var row = QueryTimes.Publishing();`n            $publish`n            row.PublishEnd = Stopwatch.GetTimestamp();")
    if ($build -eq 'candidate') {
        $getResult = "public UsbReadBlock GetResult(short token)`n        {`n            lock (owner._gate)`n            {"
        $text = Replace-Once $text $getResult ($getResult.Replace('lock (owner._gate)', "var row = Volatile.Read(ref QueryTimes.Current);`n            row.LockStart = Stopwatch.GetTimestamp();`n            lock (owner._gate)") + "`n                row.LockAcquired = Stopwatch.GetTimestamp();")
    }
    ("using System.Diagnostics;`n" + $text) | Set-Content -LiteralPath $session -Encoding utf8
    $consumer = (New-Item -ItemType Directory -Path (Join-Path $copy consumer)).FullName
    Copy-Item -LiteralPath "$PSScriptRoot/Program.cs","$copy/samples/UsbSharp.Console/Usb2CanFdProtocol.cs" -Destination $consumer
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework>
    <AssemblyName>UsbSharp.Tests</AssemblyName><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="../src/UsbSharp/UsbSharp/UsbSharp.csproj" /></ItemGroup>
</Project>
"@ | Set-Content "$consumer/Diagnostics.csproj" -Encoding utf8
    & $cli build "$consumer/Diagnostics.csproj" -c Release -warnaserror -v:q --nologo
    if ($LASTEXITCODE) { throw "编译 $build 失败。" }
}
for ($pair = 1; $pair -le 6; $pair++) {
    $order = if ($pair % 2) { 'base','candidate' } else { 'candidate','base' }
    foreach ($build in $order) {
        & $cli "$work/$build/consumer/bin/Release/net11.0-windows/UsbSharp.Tests.dll" $raw $build $pair
        if ($LASTEXITCODE) { throw "真机第 $pair 对 $build 失败。" }
    }
}
[IO.Compression.ZipFile]::CreateFromDirectory($raw, $reportPath)
