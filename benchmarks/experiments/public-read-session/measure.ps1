# 在本仓库的 artifacts/packages 中先放入 verify-package.ps1 生成的预览包。
param([Parameter(Mandatory)][string]$Report)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../..").Path
$dest = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $dest) { throw '请选择新的 JSONL 报告文件名。' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('UsbSharp-read-baseline-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
Copy-Item -LiteralPath "$PSScriptRoot/Program.cs", "$root/samples/UsbSharp.Console/Usb2CanFdProtocol.cs",
    "$root/samples/PackageConsumer/PackageConsumer.csproj", "$root/global.json" -Destination $work
$cli = "$root/.dotnet/dotnet.exe"
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
Push-Location $work
try {
    & $cli restore --source "$root/artifacts/packages" --packages ./packages
    if ($LASTEXITCODE) { throw '本地包还原失败。' }
    & $cli build -c Release --no-restore -warnaserror
    if ($LASTEXITCODE) { throw '外部消费程序编译失败。' }
    foreach ($pair in 'single 1','session 1','session 4','single 4','single 4','session 4',
        'session 1','single 1','session 4','single 4','single 1','session 1') {
        $options = $pair.Split(' ')
        & $cli bin/Release/net11.0-windows/PackageConsumer.dll @options | Tee-Object -FilePath $dest -Append
        if ($LASTEXITCODE) { throw '真机查询或校验失败。' }
    }
} finally { Pop-Location }
