param(
    [Parameter(Mandatory)][string]$Report,
    [ValidateRange(1, 300)][int]$Seconds = 10,
    [ValidateRange(1, 96)][int]$Window = 14,
    [ValidateSet('raw-off', 'raw-on')][string]$Policy = 'raw-off'
)

$ErrorActionPreference = 'Stop'
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
if (Test-Path -LiteralPath $target) { throw "报告已存在：$target" }
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target)) | Out-Null
$device = @(Get-PnpDevice -PresentOnly | Where-Object InstanceId -Like 'USB\VID_34B7&PID_6877&MI_00\*')
if ($device.Count -ne 1) { throw "需要一台在线的 DM-USB2CANFD-S，找到 $($device.Count) 台。" }
$location = @((Get-PnpDeviceProperty -InstanceId $device[0].InstanceId -KeyName 'DEVPKEY_Device_LocationPaths').Data)[0]
$scheme = [regex]::Match((powercfg /getactivescheme), '(?i)[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}').Value
if (!$location -or !$scheme) { throw '无法读取 USB 位置路径或活动电源计划。' }

$project = Join-Path $PSScriptRoot '../benchmarks/UsbSharp.Benchmarks'
dotnet run --project $project -c Release -- usb2canfd-series $Seconds $Window $Policy $location $scheme $target
if ($LASTEXITCODE -ne 0) { throw "板卡基线采集失败，退出码 $LASTEXITCODE。" }
