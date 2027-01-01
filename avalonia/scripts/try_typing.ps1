# 文字入力の測定（B04）を、Windows に付いてくる日本語入力で動かす。GitHub Actions の Windows だけで使う。
# 実行環境に日本語入力を入れられないことがあるので、失敗しても配布物の合否にはしない。
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Raw
)
$ErrorActionPreference = "Stop"
$watch = [Diagnostics.Stopwatch]::StartNew()
Add-WindowsCapability -Online -Name "Language.Basic~~~ja-JP~0.0.1.0" | Out-Host
Set-WinUserLanguageList (New-WinUserLanguageList ja-JP) -Force
"日本語入力の準備 $([int]$watch.Elapsed.TotalSeconds) 秒"
Get-WinUserLanguageList | Out-Host
$results = Join-Path $Package "results"
if (Test-Path $results) { Move-Item $results "$results-before" }
python (Join-Path $Package "measure/measure.py") redisplay --drive ssd --photos $Raw --data-origin synthetic --runs 1
if ($LASTEXITCODE) { throw "文字入力の測定が止まりました" }
$rows = Import-Csv (Join-Path $results "avalonia-ssd-redisplay-run1.csv") | Where-Object scenario -eq "B04"
$rows | Group-Object input_kind, image_loading, status | ForEach-Object { "$($_.Name): $($_.Count) 件" }
$rows | Where-Object status -eq "ok" | ForEach-Object { [double]$_.ended_ms - [double]$_.started_ms } | Measure-Object -Minimum -Average -Maximum | Out-Host
if (@($rows | Where-Object status -eq "ok").Count -ne 80) { throw "80 打のうち、記録できないものがあります" }
