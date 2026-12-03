param(
    [Parameter(Mandatory)] [string]$LibUsbRoot
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $LibUsbRoot).Path
$includes = Join-Path $root 'include'
$nativeDirectory = Join-Path $root 'VS2022/MS64/dll'
$importLibrary = Join-Path $nativeDirectory 'libusb-1.0.lib'
$dll = Join-Path $nativeDirectory 'libusb-1.0.dll'
foreach ($file in @((Join-Path $includes 'libusb.h'), $importLibrary, $dll)) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) { throw "未找到官方 x64 发行包文件 $file" }
}

$gcc = (Get-Command gcc -CommandType Application | Select-Object -First 1).Source
$target = & $gcc -dumpmachine
if ($LASTEXITCODE -ne 0 -or $target -ne 'x86_64-w64-mingw32') { throw '需要 x64 MinGW-w64 GCC。' }
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$output = Join-Path $repository 'artifacts/libusb-c'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$exe = Join-Path $output 'usb2canfd-libusb-c.exe'
& $gcc -std=c11 -O2 -Wall -Wextra -Werror -I $includes (Join-Path $PSScriptRoot 'loopback.c') $importLibrary -o $exe
if ($LASTEXITCODE -ne 0) { throw 'C 基准编译失败。' }
Copy-Item -LiteralPath $dll -Destination $output
& $exe --check-accounting
if ($LASTEXITCODE -ne 0) { throw 'C 基准的板卡计数回归失败。' }
Write-Output $exe
