param(
    [Parameter(Mandatory)][string]$LibUsbDll,
    [Parameter(Mandatory)][string]$Report,
    [ValidateRange(1,300)][int]$Seconds = 10,
    [ValidateRange(1,30)][int]$Pairs = 6
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'benchmarks/UsbSharp.LibUsbDotNetComparison'
$native = (Resolve-Path -LiteralPath $LibUsbDll).Path
$reportPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
$null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($reportPath))
$board = @(Get-PnpDevice -PresentOnly | Where-Object InstanceId -Like 'USB\VID_34B7&PID_6877&MI_00\*')
if ($board.Count -ne 1) { throw "需要一个在线的 USB2CANFD-S 接口，找到 $($board.Count) 个。" }
$service = (Get-PnpDeviceProperty -InstanceId $board[0].InstanceId -KeyName DEVPKEY_Device_Service).Data
if ($service -ne 'WinUSB') { throw "当前驱动服务为 $service，预期 WinUSB。" }
$location = @((Get-PnpDeviceProperty -InstanceId $board[0].InstanceId -KeyName DEVPKEY_Device_LocationPaths).Data)[0]
$scheme = [regex]::Match((powercfg /getactivescheme), '(?i)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}').Value
dotnet build $project -c Release --nologo -v:q
if ($LASTEXITCODE) { throw 'Release 构建失败。' }
$app = Join-Path $project 'bin/Release/net11.0-windows/UsbSharp.LibUsbDotNetComparison.dll'
$identityJson = & dotnet $app --identity
if ($LASTEXITCODE) { throw '无法读取本次构建的程序集标识。' }
$identity = $identityJson | ConvertFrom-Json
$stream = [IO.File]::Open($reportPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
$writer = [IO.StreamWriter]::new($stream)
$writer.AutoFlush = $true
$load = $null
try {
    $writer.WriteLine((@{ Event='Start'; Build=$identity; Utc=[DateTimeOffset]::UtcNow; Seconds=$Seconds; Pairs=$Pairs; Driver=$service;
        PowerScheme=$scheme; UsbLocation=$location; Cpu=$env:PROCESSOR_IDENTIFIER; OS=[Environment]::OSVersion.VersionString;
        NativeSha256=(Get-FileHash -LiteralPath $native).Hash } | ConvertTo-Json -Compress))
    for ($pair=0; $pair -le $Pairs; $pair++) {
        $duration = if ($pair -eq 0) { 2 } else { $Seconds }
        $order = if ($pair % 2 -eq 0) { 'usbsharp','libusbdotnet' } else { 'libusbdotnet','usbsharp' }
        foreach ($mode in $order) {
            $arguments = @($app, $mode, $duration)
            if ($mode -eq 'libusbdotnet') { $arguments += $native }
            $lines = @(& dotnet @arguments 2>&1)
            if ($LASTEXITCODE) { throw "第 $pair 对 $mode 退出码 $LASTEXITCODE。$($lines -join [Environment]::NewLine)" }
            $json = @($lines | Where-Object { "$_".StartsWith('{') })
            if ($json.Count -ne 1) { throw "第 $pair 对 $mode 缺少唯一的测量结果。" }
            $run = $json[0] | ConvertFrom-Json
            if ($run.RxLatencySamples -le 0 -or $run.WindowTransfers -le 0) { throw '窗口内没有有效样本。' }
            if ($null -eq $load) { $load = $run.Workload }
            if ($run.Workload.Firmware -ne $load.Firmware -or $run.Workload.ChannelTiming -ne $load.ChannelTiming -or
                $run.Workload.CanClockHz -ne $load.CanClockHz) { throw '固件或 CAN 位定时发生变化。' }
            $writer.WriteLine((@{Event='Run';Pair=$pair;Mode=$mode;Result=$run} | ConvertTo-Json -Compress -Depth 6))
            Write-Output ("{0} {1} {2:N1} 帧/秒，校验 {3} 帧" -f $pair, $mode, $run.FramesPerSecond, $run.RxVerified)
        }
    }
    $writer.WriteLine('{"Event":"Completed"}')
}
catch {
    $writer.WriteLine((@{ Event='Failed'; Error=$_.Exception.Message } | ConvertTo-Json -Compress))
    throw
}
finally { $writer.Dispose() }
