param([switch]$IncludeX86)

$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $repositoryRoot
try {
    dotnet --version
    if ($LASTEXITCODE -ne 0) { throw '未找到 global.json 要求的 .NET 11 SDK。' }
    dotnet build 'src/UsbSharp/UsbSharp.slnx' -c Release --nologo -warnaserror
    if ($LASTEXITCODE -ne 0) { throw 'Release 构建未通过。' }

    dotnet run --project 'tests/UsbSharp.Tests/UsbSharp.Tests.csproj' -c Release --no-build
    if ($LASTEXITCODE -ne 0) { throw '默认架构回归测试未通过。' }

    if ($IncludeX86) {
        $x86Dotnet = Join-Path $repositoryRoot '.dotnet-x86/dotnet.exe'
        if (!(Test-Path -LiteralPath $x86Dotnet)) {
            $x86Dotnet = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'dotnet/dotnet.exe'
        }
        if (!(Test-Path -LiteralPath $x86Dotnet)) { throw '未找到 x86 dotnet；需要安装 x86 .NET 11 运行时。' }
        & $x86Dotnet 'tests/UsbSharp.Tests/bin/Release/net11.0-windows/UsbSharp.Tests.dll'
        if ($LASTEXITCODE -ne 0) { throw 'x86 回归测试未通过。' }
    }
}
finally {
    Pop-Location
}
