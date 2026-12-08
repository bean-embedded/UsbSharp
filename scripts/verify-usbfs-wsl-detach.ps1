param([Parameter(Mandatory)][ValidatePattern('^\d+-\d+(\.\d+)*$')][string]$BusId)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$usb = Join-Path $env:ProgramFiles 'usbipd-win/usbipd.exe'
$board = '^\s*' + [regex]::Escape($BusId) + '\s+34b7:6877\s'
function BoardRow([string]$state) {
    # usbipd reports unrelated filter warnings on stderr; match identity in stdout only.
    & $usb list | Where-Object { $_ -match $board -and $_ -match ('\s' + $state + '\s*$') }
}
if (@(BoardRow 'Attached').Count -ne 1) { throw 'Expected the attached USB2CANFD-S at the supplied BUSID.' }
$detached = $false
$ready = $false
Push-Location -LiteralPath $root
try {
    $dll = 'tests/UsbSharp.Linux.Tests/bin/Release/net11.0/UsbSharp.Linux.Tests.dll'
    wsl -d Ubuntu-22.04 -- timeout 20s /home/beanpaste/.dotnet/dotnet $dll board-l2-disconnect | ForEach-Object {
        Write-Host $_
        if ($_ -like 'READY *') {
            $ready = $true
            & $usb detach --busid $BusId
            if ($LASTEXITCODE -ne 0) { throw 'usbipd detach failed' }
            $detached = $true
        }
    }
    if ($LASTEXITCODE -ne 0 -or !$ready -or !$detached) { throw 'In-flight disconnect probe failed.' }
} finally {
    Pop-Location
    if ($detached) {
        $until = (Get-Date).AddSeconds(8)
        do {
            if (@(BoardRow 'Shared').Count -eq 1) { break }
            Start-Sleep -Milliseconds 400
        } while ((Get-Date) -lt $until)
        if (@(BoardRow 'Shared').Count -ne 1) { throw 'Board did not return to Shared.' }
        & $usb attach --wsl Ubuntu-22.04 --busid $BusId
        if ($LASTEXITCODE -ne 0) { throw 'usbipd reattach failed' }
        wsl -d Ubuntu-22.04 -- udevadm settle --timeout=10
    }
}
