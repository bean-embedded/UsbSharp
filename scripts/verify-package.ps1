param(
    [Guid]$InterfaceClass = 'cdb3b5ad-293b-4663-aa36-1aae46463776',
    [switch]$Inspect
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dotnet = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $dotnet)) { $dotnet = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source }

# 消费项目、唯一的包源和全新包缓存都在仓库外，保留该目录以便复查。
$work = Join-Path ([IO.Path]::GetTempPath()) ('UsbSharp-consumer-' + [Guid]::NewGuid().ToString('N'))
if ([IO.Path]::GetFullPath($work).StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'TEMP 在仓库内，请选择仓库外的临时目录。'
}
$consumer = Join-Path $work 'consumer'
$feed = Join-Path $work 'feed'
$cache = Join-Path $work 'packages'
New-Item -ItemType Directory -Path $consumer, $feed | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'global.json') -Destination $work
foreach ($file in 'PackageConsumer.csproj', 'Program.cs', 'ReadExamples.cs', 'DeviceInspection.cs') {
    Copy-Item -LiteralPath (Join-Path $root "samples/PackageConsumer/$file") -Destination $consumer
}
@"
<configuration>
  <packageSources><clear /><add key="local" value="feed" /></packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
</configuration>
"@ | Set-Content -LiteralPath (Join-Path $work 'NuGet.Config') -Encoding utf8
Write-Host "仓库外消费工程：$consumer"

Push-Location -LiteralPath $root
try {
    & $dotnet pack src/UsbSharp/UsbSharp/UsbSharp.csproj -c Release --nologo -o $feed
    if ($LASTEXITCODE -ne 0) { throw 'Release 打包失败。' }
} finally { Pop-Location }

Push-Location -LiteralPath $consumer
try {
    & $dotnet --version
    if ($LASTEXITCODE -ne 0) { throw '消费项目未找到 .NET 11 SDK。' }
    & $dotnet restore --configfile ../NuGet.Config --packages $cache --nologo
    if ($LASTEXITCODE -ne 0) { throw '从本地源还原失败。' }
    & $dotnet build -c Release --no-restore --nologo -warnaserror
    if ($LASTEXITCODE -ne 0) { throw '消费项目编译失败。' }

    $assets = Get-Content -LiteralPath 'obj/project.assets.json' -Raw | ConvertFrom-Json -AsHashtable
    $target = @($assets.targets.Values)[0]
    $packageId = @($target.Keys | Where-Object { $_ -like 'UsbSharp/*' })
    if ($packageId.Count -ne 1 -or $target[$packageId[0]].type -ne 'package') { throw '没有解析到 UsbSharp 包。' }
    $runtimeAssets = $target[$packageId[0]].runtime.Keys
    Write-Host "已解析 $($packageId[0]) -> $($runtimeAssets -join ', ')"
    $dllAsset = @($runtimeAssets | Where-Object { $_ -like '*/UsbSharp.dll' })[0]
    $xmlPath = Join-Path $cache ($packageId[0].ToLowerInvariant() + '/' + [IO.Path]::ChangeExtension($dllAsset, 'xml'))
    [xml]$apiDocs = Get-Content -LiteralPath $xmlPath -Raw -Encoding utf8
    foreach ($member in 'M:UsbSharp.UsbDevice.OpenReadSession(UsbSharp.UsbEndpoint,System.Int32,System.Int32)',
        'M:UsbSharp.UsbReadSession.ReadAsync(System.Threading.CancellationToken)', 'P:UsbSharp.UsbReadBlock.Data') {
        $entry = $apiDocs.SelectSingleNode("//member[@name='$member']")
        if (!$entry.summary -or !$entry.exception) { throw "公开成员缺少 XML 使用或异常说明：$member" }
    }
    $appArguments = @($InterfaceClass.ToString('D'))
    if ($Inspect) { $appArguments += '--inspect' }
    & $dotnet 'bin/Release/net11.0-windows/PackageConsumer.dll' @appArguments
    if ($LASTEXITCODE -ne 0) { throw '消费项目运行失败。' }
} finally { Pop-Location }

$package = Get-ChildItem -LiteralPath $feed -Filter '*.nupkg' -File
$output = New-Item -ItemType Directory -Path (Join-Path $root 'artifacts/packages') -Force
Copy-Item -LiteralPath $package.FullName -Destination $output.FullName -Force
Write-Host "已验证的包：$(Join-Path $output.FullName $package.Name)"
