param(
    [Parameter(Mandatory)][string]$Plan,
    [Parameter(Mandatory)][string]$Binaries,
    [Parameter(Mandatory)][string]$Report,
    [string]$BaseDll, [string]$CandidateDll
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../../../..").Path
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
$config = Get-Content -Raw -LiteralPath $Plan | ConvertFrom-Json
if ($config.phase -notin ('calibration','formal')) { throw '计划缺少实验阶段。' }
$zip = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $zip) { throw '请选择新报告路径。' }
if ($BaseDll -or $CandidateDll) {
    if (Test-Path -LiteralPath $Binaries) { throw '首次构建时请选择新的输出目录。' }
    $source = (New-Item -ItemType Directory -Path "$Binaries/source").FullName
    Copy-Item "$root/benchmarks/experiments/public-read-session/Program.cs","$root/samples/UsbSharp.Console/Usb2CanFdProtocol.cs" $source
    Copy-Item -LiteralPath $BaseDll -Destination "$source/UsbSharp.dll"
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><Reference Include="UsbSharp"><HintPath>UsbSharp.dll</HintPath></Reference></ItemGroup>
</Project>
"@ | Set-Content "$source/Queries.csproj" -Encoding utf8
    & $cli build "$source/Queries.csproj" -c Release -o "$Binaries/base" -warnaserror --nologo -v:q
    if ($LASTEXITCODE) { throw '调用方构建失败。' }
    Copy-Item -Recurse "$Binaries/base" "$Binaries/candidate"
    Copy-Item -LiteralPath $CandidateDll -Destination "$Binaries/candidate/UsbSharp.dll" -Force
}
$prior = Get-Content -LiteralPath "$PSScriptRoot/../crossover/windows.jsonl" | ForEach-Object { $_ | ConvertFrom-Json }
$hashes = @{}
foreach ($arm in 'base','candidate') {
    $hashes[$arm] = (Get-FileHash "$Binaries/$arm/UsbSharp.dll").Hash
    $expected = @($prior | Where-Object arm -eq $arm | ForEach-Object { $_.result.sha256 } | Sort-Object -Unique)
    if ($expected.Count -ne 1 -or $hashes[$arm] -ne $expected[0]) { throw "$arm 库与原始记录不符。" }
}
$caller = (Get-FileHash "$Binaries/base/Queries.dll").Hash
if ($caller -ne (Get-FileHash "$Binaries/candidate/Queries.dll").Hash -or
    ($config.phase -eq 'formal' -and $caller -ne $config.runnerSha256)) { throw '调用方哈希不符。' }
$raw = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ('usbsharp-long-' + [guid]::NewGuid()))).FullName
Copy-Item -LiteralPath $Plan -Destination "$raw/plan.json"
$sdk = & $cli --version
if ($config.phase -eq 'formal' -and $sdk -ne $config.sdk) { throw 'SDK 版本与校准不符。' }
for ($i = 0; $i -lt $config.schedule.Count; $i++) {
    $seq = $config.schedule[$i]
    for ($p = 0; $p -lt 4; $p++) {
        $label = [string]$seq[$p]
        $arm = if ($config.phase -eq 'formal' -and $label -eq 'B') { 'candidate' } else { 'base' }
        $utc = [DateTimeOffset]::UtcNow.ToString('o')
        $lines = @(& $cli "$Binaries/$arm/Queries.dll" session 1 --hot-queries $config.hotQueries)
        if ($LASTEXITCODE -or $lines.Count -ne 2) { throw "第 $($i+1) 组位置 $($p+1) 采集失败。原始数据在 $raw" }
        for ($r = 0; $r -lt 2; $r++) {
            $data = $lines[$r] | ConvertFrom-Json
            $n = if ($r -eq 0) { $config.warmQueries } else { $config.hotQueries }
            if ($data.sha256 -ne $hashes[$arm] -or $data.validated -ne $n -or $data.round -ne $r+1) { throw '窗口的库、轮次或应答数不符。' }
            [ordered]@{block=$i+1; position=$p+1; label=$label; arm=$arm; utc=$utc; sdk=$sdk; runnerSha256=$caller; result=$data} |
                ConvertTo-Json -Compress -Depth 4 | Add-Content -LiteralPath "$raw/windows.jsonl" -Encoding utf8
        }
    }
    if (($i+1)%4 -eq 0) { Write-Output "完成 $($i+1)/$($config.schedule.Count) 组。" }
}
[IO.Compression.ZipFile]::CreateFromDirectory($raw,$zip)
