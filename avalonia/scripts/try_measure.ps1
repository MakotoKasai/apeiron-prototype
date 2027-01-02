# 配布物の測定を、架空の RAW で最後まで動かす。GitHub Actions の Windows だけで使う。
# ここで出る時間は、画面の性能の違う仮想の PC のもので、候補の性能としては使わない。
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Raw
)
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $true
$measure = Join-Path $Package "measure/measure.py"
$results = Join-Path $Package "results"

python $measure check --photos $Raw --skip-typing
# 日本語入力のない環境なので、文字入力（B04）は省く
python $measure redisplay --drive ssd --photos $Raw --data-origin synthetic --runs 1 --skip-typing
python $measure summary

$rows = Import-Csv (Join-Path $results "avalonia-ssd-redisplay-run1.csv")
# 架空の RAW は 12 枚で、最後の 1 枚は壊れている。切り替え 11 回 × 3 条件のうち、最後だけが失敗になる
$rows | Group-Object scenario, metric, prefetch, input_mode, status | ForEach-Object { "$($_.Name): $($_.Count) 件" }
$switch = @($rows | Where-Object scenario -eq "B03")
if ($switch.Count -ne 33) { throw "B03 の記録が 33 件ではありません" }
foreach ($row in $switch) {
    $allowed = if ($row.trial -eq "11") { @("failed") } elseif ($row.input_mode -eq "hold") { @("ok", "undrawn") } else { @("ok") }
    if ($row.status -notin $allowed) { throw "B03 の $($row.trial) 回目が $($row.status) です" }
}
$others = @($rows | Where-Object scenario -ne "B03")
if ($others.Count -ne 45 -or ($others | Where-Object status -ne "ok")) { throw "B01・B02・B05 の記録が正しくありません" }
$text = (Get-ChildItem $results -File | Get-Content -Raw) -join "`n"
if ($text -match "FAKE0|apeiron-fake-raw") { throw "写真の名前か場所が記録に入っています" }

# K04。日本語入力のない環境なので、測る前に止まり、記録も原稿の変更も残さないことを確かめる
$testdata = Join-Path $Package "measure/testdata/testdata.py"
$PSNativeCommandUseErrorActionPreference = $false
python $measure k04 --ime "No IME 0" --data-origin synthetic
if ($LASTEXITCODE -ne 1) { throw "日本語入力がないのに K04 を測れてしまいます" }
$PSNativeCommandUseErrorActionPreference = $true
if (Get-ChildItem (Join-Path $results "k04") -Filter *.csv) { throw "測っていない K04 の記録があります" }
foreach ($area in "work-k", "work-k04") {
    python $testdata k-verify --candidate avalonia --out (Join-Path $Package $area)
}
python $measure k-open
Start-Sleep -Seconds 5
$app = Get-Process Apeiron.Prototype
$app | Stop-Process
"K の原稿を開くコマンドで、アプリが起動しました"

# 初回の準備。再起動していなければ、初回として測らせない
python $measure reset
$PSNativeCommandUseErrorActionPreference = $false
foreach ($command in "initial", "extra") {
    python $measure $command --drive ssd --photos $Raw
    if ($LASTEXITCODE -ne 1) { throw "再起動せずに $command を測れてしまいます" }
}
$global:LASTEXITCODE = 0
