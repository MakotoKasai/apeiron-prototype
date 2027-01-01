# 配布物を画面から操作し、アプリと子プロセスの通信を Windows のイベントで観察する（G05・G07 の一部）。
# GitHub Actions の Windows だけで使う。管理者の権限が必要。作者の PC では実行しない。
#
#   pwsh avalonia/scripts/observe.ps1 -Package <展開した配布物> -Probe <Apeiron.Probe.dll> -Out <結果の置き場所>
param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$Probe,
    [Parameter(Mandatory)][string]$Out,
    [int]$IdleSeconds = 10
)
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing, System.Windows.Forms
$UIA = [System.Windows.Automation.AutomationElement]
$Tree = [System.Windows.Automation.TreeScope]
New-Item -ItemType Directory -Force $Out | Out-Null
$Package = (Resolve-Path $Package).Path
$Workspace = Join-Path $Package "test-area/avalonia/workspace"
$Exe = Join-Path $Package "app/Apeiron.Prototype.exe"
$phases = [System.Collections.Generic.List[object]]::new()
$appPids = [System.Collections.Generic.List[int]]::new()

function Wait-For([scriptblock]$Get, [string]$What, [int]$Seconds = 20) {
    $limit = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $limit) {
        $value = & $Get
        if ($value) { return $value }
        Start-Sleep -Milliseconds 200
    }
    throw "待ち時間を過ぎました: $What"
}
function Find-Element($Root, $Property, [string]$Value) {
    $condition = [System.Windows.Automation.PropertyCondition]::new($Property, $Value)
    $Root.FindFirst($Tree::Descendants, $condition)
}
function Find-Id($Root, [string]$Id) { Wait-For { Find-Element $Root $UIA::AutomationIdProperty $Id } $Id }
function Invoke-Element($Element) {
    $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Select-Entry($Window, [string]$Name) {
    $item = Wait-For { Find-Element $Window $UIA::NameProperty $Name } $Name
    $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Start-Sleep -Milliseconds 700
}
function Get-Editor($Window) {
    (Find-Id $Window "Editor").GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
}
function Set-Editor($Window, [string]$Text) {
    (Get-Editor $Window).SetValue($Text)
    Start-Sleep -Milliseconds 700
}
function Save-Editor($Window) {
    Invoke-Element (Find-Id $Window "SaveButton")
    Wait-For { (Find-Id $Window "DirtyState").Current.Name -eq "保存済み" } "保存済み" | Out-Null
}
function Save-Screen([string]$Name) {
    $size = [System.Windows.Forms.SystemInformation]::VirtualScreen
    $bitmap = [System.Drawing.Bitmap]::new($size.Width, $size.Height)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.CopyFromScreen($size.Location, [System.Drawing.Point]::Empty, $size.Size)
    $bitmap.Save((Join-Path $Out "$Name.png"))
    $graphics.Dispose(); $bitmap.Dispose()
}
function Start-App([string]$Area = "") {
    $process = if ($Area) { Start-Process $Exe -PassThru -ArgumentList "--workspace", "`"$Area`"" } else { Start-Process $Exe -PassThru }
    $appPids.Add($process.Id)
    $window = Wait-For {
        $process.Refresh()
        if ($process.HasExited) { throw "アプリが終了しました（コード $($process.ExitCode)）" }
        if ($process.MainWindowHandle -ne 0) { $UIA::FromHandle($process.MainWindowHandle) }
    } "アプリの窓"
    return $process, $window
}
function Show-Records($Window) {
    Invoke-Element (Find-Id $Window "RecordsButton")
    Start-Sleep -Milliseconds 700
}
function Stop-App($Process) {
    $Process.CloseMainWindow() | Out-Null
    if (-not $Process.WaitForExit(10000)) { throw "アプリが終了しません" }
    if ($Process.ExitCode -ne 0) { throw "アプリの終了コードが $($Process.ExitCode)" }
}
function Invoke-Phase([string]$Name, [scriptblock]$Body) {
    $begin = Get-Date
    & $Body
    Start-Sleep -Seconds 1
    $phases.Add([pscustomobject]@{ Name = $Name; Begin = $begin; End = Get-Date })
}
function Assert-Equal($Expected, $Actual, [string]$What) {
    if ($Expected -cne $Actual) { throw "$What が違います。期待: $Expected / 実際: $Actual" }
}

Copy-Item (Join-Path $Package "test-area/avalonia/faults/external-refs.md") (Join-Path $Workspace "notes")

# 架空の RAW のフォルダと、それを指す試験領域。アプリが RAW のフォルダを変えないことも確かめる
$raw = Join-Path ([IO.Path]::GetTempPath()) "apeiron-fake-raw"
$rawArea = Join-Path ([IO.Path]::GetTempPath()) "apeiron-raw-area"
dotnet $Probe raw (Join-Path $Package "test-area/avalonia/photos") $raw
python (Join-Path $PSScriptRoot "../../shared/test-data/testdata.py") prepare --candidate avalonia --photos $raw --out $rawArea
if ($LASTEXITCODE) { throw "架空の RAW の試験領域を作れません" }
function Get-RawList {
    (Get-ChildItem $raw -Recurse -Force | Sort-Object FullName | ForEach-Object {
        "$($_.Name) $($_.Length) $($_.LastWriteTimeUtc.Ticks) $((Get-FileHash -LiteralPath $_.FullName).Hash)" }) -join "`n"
}
$rawBefore = Get-RawList

# 通信（TCP・UDP、IPv4・IPv6）、名前の問い合わせ、プロセスの開始を 1 つの記録にまとめる
$etl = Join-Path ([IO.Path]::GetTempPath()) "apeiron-observe.etl"
Remove-Item $etl -ErrorAction Ignore
$PSNativeCommandUseErrorActionPreference = $true
logman create trace apeiron-observe -o $etl -ets -nb 64 256 -bs 256 -p Microsoft-Windows-Kernel-Network 0xffffffffffffffff 0xff | Out-Null
logman update trace apeiron-observe -ets -p Microsoft-Windows-DNS-Client 0xffffffffffffffff 0xff | Out-Null
logman update trace apeiron-observe -ets -p Microsoft-Windows-Kernel-Process 0x10 0xff | Out-Null
$controlPid = 0
try {
    Invoke-Phase "アプリなし" { Start-Sleep -Seconds $IdleSeconds }
    Invoke-Phase "わざと通信する処理" {
        $line = dotnet $Probe connect
        $script:controlPid = [int]($line -replace "PID ", "")
    }
    Invoke-Phase "アプリ（編集・保存・再起動）" {
        $process, $window = Start-App
        Show-Records $window
        Select-Entry $window "写真 A sample-a.jpg・メモあり"
        Set-Editor $window "窓の光`n"
        Save-Screen "1-memo"
        Save-Editor $window
        foreach ($name in "sample.md", "sample-crlf.md") {
            Select-Entry $window "ノート $name"
            $text = (Get-Editor $window).Current.Value
            Set-Editor $window ($text.Replace("光の入る範囲を変えた。", "## 選んだ理由`n`n- 窓の光が残っていた`n- 影の形"))
            Save-Editor $window
        }
        Save-Screen "2-note"
        $runtime = $process.Modules | Where-Object ModuleName -eq "coreclr.dll"
        Assert-Equal (Join-Path $Package "app\coreclr.dll") $runtime.FileName ".NET ランタイムの場所"
        Stop-App $process

        $process, $window = Start-App
        Show-Records $window
        Select-Entry $window "写真 A sample-a.jpg・メモあり"
        Assert-Equal "窓の光`n" ((Get-Editor $window).Current.Value -replace "`r`n", "`n") "再起動後のメモ"
        Select-Entry $window "写真 C sample-c.jpg・メモなし"
        Save-Screen "3-photo-c"
        Stop-App $process
    }
    Invoke-Phase "アプリ（外部参照のノート）" {
        $process, $window = Start-App
        Show-Records $window
        Select-Entry $window "ノート external-refs.md"
        Start-Sleep -Seconds 5
        Save-Screen "4-external-refs"
        $process.Refresh()
        Assert-Equal "apeiron 試作（Avalonia 版）" $process.MainWindowTitle "窓の題名"
        if (-not (Find-Element $window $UIA::NameProperty "画像：許可")) { throw "許可された画像が表示されていません" }
        Stop-App $process
    }
    Invoke-Phase "アプリ（架空の RAW）" {
        $process, $window = Start-App (Join-Path $rawArea "avalonia/workspace")
        Wait-For { (Find-Id $window "PhotoPosition").Current.Name -eq "1 / 12" } "一覧の読み込み" | Out-Null
        Save-Screen "5-raw-list"
        if (-not (Find-Element $window $UIA::NameProperty "FAKE0012.ARW 表示できません")) { throw "壊れた RAW のエラーが出ていません" }
        Select-Entry $window "FAKE0003.ARW"
        Assert-Equal "3 / 12" (Find-Id $window "PhotoPosition").Current.Name "選択の位置"
        Invoke-Element (Find-Id $window "WidenButton")
        Start-Sleep -Milliseconds 700
        Save-Screen "6-raw-portrait"
        Stop-App $process
    }
}
finally {
    logman stop apeiron-observe -ets | Out-Null
}

Assert-Equal $rawBefore (Get-RawList) "架空の RAW のフォルダ"
$cached = @(Get-ChildItem (Join-Path $rawArea "avalonia/workspace/.apeiron/cache"))
if ($cached.Count -ne 3 -or ($cached | Where-Object { $_.BaseName -ne (Get-FileHash $_.FullName).Hash })) { throw "取り出した JPEG の控えが正しくありません" }

# ---- 集計 ----
$events = Get-WinEvent -Path $etl -Oldest | ForEach-Object {
    $data = @{}
    foreach ($item in ([xml]$_.ToXml()).Event.EventData.Data) { if ($item.Name) { $data[$item.Name] = $item.'#text' } }
    [pscustomobject]@{ Time = $_.TimeCreated; Provider = $_.ProviderName; Id = $_.Id; HeaderPid = $_.ProcessId; Data = $data }
}
$starts = $events | Where-Object { $_.Provider -eq "Microsoft-Windows-Kernel-Process" -and $_.Id -eq 1 }
$family = [System.Collections.Generic.HashSet[int]]::new([int[]]$appPids)
foreach ($start in $starts) {
    if ($family.Contains([int]$start.Data.ParentProcessID)) { [void]$family.Add([int]$start.Data.ProcessID) }
}
$names = @{}
Get-Process | ForEach-Object { $names[$_.Id] = $_.ProcessName }
foreach ($start in $starts) { $names[[int]$start.Data.ProcessID] = Split-Path $start.Data.ImageName -Leaf }

$network = $events | Where-Object { $_.Provider -in "Microsoft-Windows-Kernel-Network", "Microsoft-Windows-DNS-Client" } | ForEach-Object {
    $isDns = $_.Provider -eq "Microsoft-Windows-DNS-Client"
    # 名前の問い合わせは、DNS Client のサービスが代わりに行った分は依頼元が別の項目に入る
    $owner = if ($isDns) { if ($_.Data.ClientPID) { [int]$_.Data.ClientPID } else { $_.HeaderPid } } else { [int]$_.Data.PID }
    $time = $_.Time
    [pscustomobject]@{
        Phase = ($phases | Where-Object { $time -ge $_.Begin -and $time -le $_.End } | Select-Object -First 1).Name
        Kind = if ($isDns) { "名前" } else { "TCP/UDP" }
        Pid = $owner
        Process = if ($names[$owner]) { $names[$owner] } else { "不明" }
        Query = $_.Data.QueryName
    }
}
$byApp = @($network | Where-Object { $family.Contains($_.Pid) })
$external = @($network | Where-Object { $_.Query -like "*apeiron-test.invalid*" })
$controlTcp = @($network | Where-Object { $_.Pid -eq $controlPid -and $_.Kind -eq "TCP/UDP" })
$controlDns = @($network | Where-Object { $_.Pid -eq $controlPid -and $_.Query -like "*apeiron-positive-control.invalid*" })
$children = $family.Count - $appPids.Count

$report = @(
    "OS: $((Get-CimInstance Win32_OperatingSystem).Caption) $([Environment]::OSVersion.Version)"
    "観察の方法: ETW（Kernel-Network、DNS-Client、Kernel-Process）"
    "観察した時間:"
    $phases | ForEach-Object { "  $($_.Name): $([int]($_.End - $_.Begin).TotalSeconds) 秒" }
    "わざと通信する処理の記録: TCP/UDP $($controlTcp.Count) 件、名前 $($controlDns.Count) 件"
    "架空の RAW 12 枚（1 枚は壊れたもの）: 一覧・縦位置・拡大を表示し、フォルダの内容・大きさ・更新日時は変わらない"
    "アプリを起動した回数: $($appPids.Count)、アプリが始めた子プロセス: $children"
    "アプリと子プロセスの通信: $($byApp.Count) 件"
    "外部参照の宛先への問い合わせ（全プロセス）: $($external.Count) 件"
    ""
    "時間帯・プロセスごとの件数（実行環境の通信を含む）:"
    ($network | Where-Object Phase | Group-Object Phase, Process, Kind | Sort-Object Name | ForEach-Object { "  $($_.Name): $($_.Count) 件" })
) | ForEach-Object { $_ }
$report | Tee-Object (Join-Path $Out "network.txt")
if ($controlTcp.Count -eq 0 -or $controlDns.Count -eq 0) { throw "観察が働いていることを確かめられません（未検証として扱う）" }
if ($byApp.Count -gt 0 -or $external.Count -gt 0) { throw "許可していない通信があります" }
