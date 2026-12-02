param(
    [Parameter(Mandatory)] [string]$Reporter,
    [Parameter(Mandatory)] [string[]]$Snapshot
)

$ErrorActionPreference = 'Stop'
$reporterPath = (Resolve-Path -LiteralPath $Reporter).Path
$culture = [Globalization.CultureInfo]::InvariantCulture
$pattern = [IO.Path]::GetTempFileName()
try {
    [IO.File]::WriteAllText($pattern, '<Patterns><Pattern type="*" method="*" /></Patterns>')
    foreach ($file in $Snapshot) {
        $capture = (Resolve-Path -LiteralPath $file).Path
        $report = [IO.Path]::GetTempFileName()
        try {
            $log = & $reporterPath report $capture "--pattern=$pattern" "--save-to=$report" --overwrite 2>&1
            if ($LASTEXITCODE -ne 0) { throw "dotTrace Reporter 导出失败。$log" }
            [xml]$xml = [IO.File]::ReadAllText($report)
            $times = [ordered]@{ PoolWait = 0.0; WaitAnyMultiple = 0.0; CreateEvent = 0.0; RegisterWait = 0.0; Coordinator = 0.0; Other = 0.0 }
            foreach ($fn in $xml.SelectNodes('/Report/Function')) {
                $ms = [double]::Parse($fn.GetAttribute('OwnTime'), $culture)
                # 只累计函数自身权重。实例和父调用的包含时间会重复计算同一采样。
                $group = switch -Regex -CaseSensitive ($fn.GetAttribute('FQN')) {
                    '^System\.Threading\.(LowLevelLifoSemaphore|LowLevelThreadBlocker)\.' { 'PoolWait'; break }
                    '^System\.Threading\.WaitHandle\.WaitAnyMultiple$' { 'WaitAnyMultiple'; break }
                    'CreateEvent' { 'CreateEvent'; break }
                    'RegisterWait' { 'RegisterWait'; break }
                    '^UsbSharp\.Transfers\.EventCompletionCoordinator' { 'Coordinator'; break }
                    default { 'Other' }
                }
                $times[$group] += $ms
            }
            $total = ($times.Values | Measure-Object -Sum).Sum
            if ($total -le 0) { throw "快照缺少函数自身时间。$capture" }
            $percent = [ordered]@{}
            foreach ($group in $times.Keys) { $percent[$group] = [math]::Round(100 * $times[$group] / $total, 2) }
            [pscustomobject]@{ Snapshot = $capture; SampledOwnMilliseconds = $total; OwnPercent = $percent } | ConvertTo-Json -Depth 3 -Compress
        }
        finally { [IO.File]::Delete($report) }
    }
}
finally { [IO.File]::Delete($pattern) }
