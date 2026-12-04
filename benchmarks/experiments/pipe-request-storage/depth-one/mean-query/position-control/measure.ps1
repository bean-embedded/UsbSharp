param(
    [Parameter(Mandatory)][string]$BaseRunner,
    [Parameter(Mandatory)][string]$Report
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../../../../../..").Path
$cli = Join-Path $root '.dotnet/dotnet.exe'
if (!(Test-Path -LiteralPath $cli)) { $cli = (Get-Command dotnet).Source }
$runner = (Resolve-Path -LiteralPath $BaseRunner).Path
$reference = Get-Content -LiteralPath "$PSScriptRoot/../crossover/windows.jsonl" |
    ForEach-Object { $_ | ConvertFrom-Json } | Where-Object arm -eq 'base' | Select-Object -First 1
$runnerHash = (Get-FileHash -LiteralPath $runner).Hash
$libraryHash = (Get-FileHash -LiteralPath (Join-Path (Split-Path $runner) 'UsbSharp.dll')).Hash
if ($libraryHash -ne $reference.result.sha256 -or $runnerHash -ne $reference.runnerSha256) {
    throw '请选择交叉实验中原版基线目录下的 Queries.dll。'
}
if (Test-Path -LiteralPath $Report) { throw '请选择新的 JSONL 文件，以免混入旧窗口。' }
$sdk = & $cli --version
for ($block = 1; $block -le 48; $block++) {
    for ($position = 1; $position -le 4; $position++) {
        $utc = [DateTimeOffset]::UtcNow.ToString('o')
        $lines = @(& $cli $runner session 1)
        if ($LASTEXITCODE -or $lines.Count -ne 2) { throw "第 $block 组位置 $position 运行失败。" }
        for ($i = 0; $i -lt 2; $i++) {
            $r = $lines[$i] | ConvertFrom-Json
            if ($r.sha256 -ne $libraryHash -or $r.round -ne $i+1 -or $r.validated -ne 2048 -or
                $r.mode -ne 'session' -or $r.depth -ne 1 -or $r.sumOutTicks -le 0) {
                throw "第 $block 组位置 $position 的库版本、负载或结果与计划不符。"
            }
            [ordered]@{block=$block; position=$position; utc=$utc; sdk=$sdk; runnerSha256=$runnerHash; result=$r} |
                ConvertTo-Json -Compress -Depth 3 | Add-Content -LiteralPath $Report -Encoding utf8
        }
    }
}
