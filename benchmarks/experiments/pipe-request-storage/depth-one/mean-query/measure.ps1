param(
    [Parameter(Mandatory)][string]$BaseDll,
    [Parameter(Mandatory)][string]$CandidateDll,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../../..").Path
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path $cli)) { $cli = (Get-Command dotnet).Source }
if (Test-Path -LiteralPath $Report) { throw '请选择新的 JSONL 文件。' }
$work = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("usbsharp-mean-" + [guid]::NewGuid()))).FullName
$libs = @{base=(Resolve-Path -LiteralPath $BaseDll).Path; candidate=(Resolve-Path -LiteralPath $CandidateDll).Path}
$hash = @{}
foreach ($arm in $libs.Keys) { $hash[$arm] = (Get-FileHash -LiteralPath $libs[$arm]).Hash }
if ($hash.base -eq $hash.candidate) { throw '两个待测库相同。' }
Copy-Item "$root/benchmarks/experiments/public-read-session/Program.cs","$root/samples/UsbSharp.Console/Usb2CanFdProtocol.cs" $work
Copy-Item -LiteralPath $libs.base -Destination "$work/UsbSharp.dll"
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework><Nullable>enable</Nullable><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><Reference Include="UsbSharp"><HintPath>UsbSharp.dll</HintPath></Reference></ItemGroup>
</Project>
"@ | Set-Content "$work/Queries.csproj" -Encoding utf8
& $cli build "$work/Queries.csproj" -c Release -o "$work/base" -warnaserror --nologo -v:q
if ($LASTEXITCODE) { throw '基准程序编译失败。' }
Copy-Item -Recurse "$work/base" "$work/candidate"
Copy-Item -LiteralPath $libs.candidate -Destination "$work/candidate/UsbSharp.dll" -Force
$runnerHash = (Get-FileHash "$work/base/Queries.dll").Hash
$sdk = & $cli --version
for ($pair = 1; $pair -le 24; $pair++) {
    $order = if ($pair % 2) { 'base','candidate' } else { 'candidate','base' }
    foreach ($arm in $order) {
        $utc = [DateTimeOffset]::UtcNow.ToString('o')
        $lines = @(& $cli "$work/$arm/Queries.dll" session 1)
        if ($LASTEXITCODE -or $lines.Count -ne 2) { throw "第 $pair 组 $arm 运行失败。" }
        for ($i = 0; $i -lt 2; $i++) {
            $r = $lines[$i] | ConvertFrom-Json
            if ($r.round -ne $i+1 -or $r.validated -ne 2048 -or $r.sha256 -ne $hash[$arm] -or
                $r.mode -ne 'session' -or $r.depth -ne 1 -or $r.sumWaitTicks -le 0 -or
                $r.sumRoundTripTicks -lt $r.sumWaitTicks -or $r.windowTicks -lt $r.sumRoundTripTicks) {
                throw "第 $pair 组 $arm 的构建、应答数或计时范围不符。"
            }
            [ordered]@{pair=$pair; arm=$arm; utc=$utc; sdk=$sdk; runnerSha256=$runnerHash; result=$r} |
                ConvertTo-Json -Compress -Depth 3 | Add-Content -LiteralPath $Report -Encoding utf8
        }
    }
}
