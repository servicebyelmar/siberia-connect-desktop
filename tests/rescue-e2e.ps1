# ИЗОЛИРОВАННЫЙ e2e «целостный откат» (fix/update-rescue): тихая установка обновления срывается на замене файла ядра.
# Боевые серверы закрыты (e2e-common.ps1: hosts + брандмауэр), вход синтетический, VPN — собственный Xray.
#   C1–C2  контроль: публичный 1.10.0 (без исправления) — после сбоя приложение не возвращается (исходная ошибка).
#   R1–R5  установщик ветки: после сбоя ВСЕ файлы приложения совпадают с прежней версией по SHA-256, запущена именно она,
#          вход/подписка/ключ/Device ID/узлы на месте, VPN подключается.
#   R6–R7  вернуть файл невозможно (имитация): смешанная папка НЕ запускается, запущена целостная копия «.rollback».
#   R8–R9  причина устранена: следующая установка сначала чинит папку из копии, затем ставит обновление; VPN работает.
param(
    [Parameter(Mandatory = $true)][string]$NewInstaller,
    [Parameter(Mandatory = $true)][string]$Out
)
$ErrorActionPreference = 'Stop'
[IO.Directory]::CreateDirectory($Out) | Out-Null
. (Join-Path $PSScriptRoot 'e2e-common.ps1')
$results = New-Object System.Collections.Generic.List[object]
function Rec([string]$id, [string]$title, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ id = $id; title = $title; ok = $ok; detail = $detail })
    Write-Output ('[{0}] {1} — {2} {3}' -f ($(if ($ok) { 'OK' } else { 'FAIL' })), $id, $title, $(if ($detail) { '| ' + $detail } else { '' }))
}
$new = (Resolve-Path -LiteralPath $NewInstaller).Path
$app = Join-Path $env:LOCALAPPDATA 'Programs\Siberia Connect'
$bak = "$app.rollback"
$exe = Join-Path $app 'SiberiaConnect.exe'
$data = Join-Path $env:LOCALAPPDATA 'SiberiaConnect'
$log = Join-Path $data 'logs\app.log'
function Version([string]$e = $exe) { if (Test-Path $e) { (Get-Item $e).VersionInfo.ProductVersion -replace '\+.*$', '' } else { '' } }
function Procs() { @(Get-Process -Name SiberiaConnect -ErrorAction SilentlyContinue) }
function KillAll() { Procs | Stop-Process -Force -ErrorAction SilentlyContinue; Start-Sleep -Seconds 2 }
function LogText() { if (Test-Path $log) { Get-Content $log -Raw } else { '' } }
function CmdLines() { @(Get-CimInstance Win32_Process -Filter "Name='SiberiaConnect.exe'" | ForEach-Object { $_.CommandLine }) -join ' || ' }
Add-Type -AssemblyName System.Security
function ReadState() {
    $f = Join-Path $data 'state.dat'
    if (-not (Test-Path $f)) { return $null }
    $raw = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($f), [Text.Encoding]::UTF8.GetBytes('SiberiaConnect.state.v1'), 'CurrentUser')
    $j = [Text.Encoding]::UTF8.GetString($raw) | ConvertFrom-Json
    [pscustomobject]@{ sub = $j.SubUrl; token = $j.AuthToken; device = $j.DeviceId; servers = @($j.Servers).Count; code = $j.LoginCode }
}
function SameState($a, $b) { ($null -ne $a) -and ($null -ne $b) -and ($a.sub -eq $b.sub) -and ($a.token -eq $b.token) -and ($a.device -eq $b.device) -and ($a.servers -eq $b.servers) -and ($a.code -eq $b.code) }
$victimDir = Join-Path $app 'core'
$victim = Join-Path $victimDir 'geoip.dat'
# Два вида сбоя:
#   Unreadable — запрет «W» (включает SYNCHRONIZE): файл нельзя ни заменить, ни прочитать → копию сделать нельзя.
#   Locked     — файл открыт ОТДЕЛЬНЫМ процессом только на чтение (как антивирус/занятый файл): копия делается, заменить нельзя.
#                Restart Manager установщика этот процесс не закроет: он смотрит только *.exe/*.dll (CloseApplicationsFilter).
$script:Locker = $null
function Breaks([string]$mode = 'Locked') {
    if ($mode -eq 'Unreadable') {
        & icacls $victimDir /deny "$($env:USERNAME):(DC)" | Out-Null
        & icacls $victim /deny "$($env:USERNAME):(D,W,WD,AD)" | Out-Null
    }
    else {
        $script:Locker = Start-Process pwsh -ArgumentList '-NoProfile', '-Command', "`$f=[IO.File]::Open('$victim','Open','Read','Read'); Start-Sleep 3600" -PassThru -WindowStyle Hidden
        Start-Sleep -Seconds 3
    }
}
function Heal() {
    & icacls $victim /remove:d "$($env:USERNAME)" | Out-Null
    & icacls $victimDir /remove:d "$($env:USERNAME)" | Out-Null
    if ($script:Locker) { $script:Locker | Stop-Process -Force -ErrorAction SilentlyContinue; $script:Locker = $null; Start-Sleep -Seconds 1 }
}
function RunSetup([string]$file, [string]$tag) {
    $lg = Join-Path $Out "setup-$tag.log"
    $p = Start-Process $file -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/LOG=`"$lg`"" -PassThru
    if (-not $p.WaitForExit(300000)) { throw "установщик ($tag) не завершился за 300 с" }
    return $p.ExitCode
}
function WaitProc([int]$sec) { $t = Get-Date; while (((Get-Date) - $t).TotalSeconds -lt $sec) { if ((Procs).Count -ge 1) { return $true }; Start-Sleep -Seconds 1 }; return $false }
function SetupLog([string]$tag) { $f = Join-Path $Out "setup-$tag.log"; if (Test-Path $f) { Get-Content $f -Raw } else { '' } }
function ConnectVpn([string]$e = $exe) {
    KillAll
    $mark = (LogText).Length; $x0 = XrayAccepted
    Start-Process $e -ArgumentList '--connect'
    $t0 = Get-Date; $conn = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 150) {
        Start-Sleep -Seconds 3
        if ((LogText).Substring([Math]::Min($mark, (LogText).Length)) -match 'connected: ') { $conn = $true; break }
    }
    Start-Sleep -Seconds 3
    $d = (XrayAccepted) - $x0
    KillAll
    return @{ ok = ($conn -and $d -gt 0); detail = "connected=$conn, соединений в собственном Xray +$d" }
}

try {
    Rec 'I0' 'изоляция: боевые домены и адреса недоступны с раннера' (Isolate $Out) ((Get-Content (Join-Path $Out 'isolation.txt') -Raw) -replace "`r`n", ' ; ')
    $xr = Start-Xray (Join-Path $Out 'xray')
    $old = Get-OldInstaller $Out
    Rec 'R0a' "публичный $($script:OldVer) взят из релиза GitHub, SHA-256 как в опубликованном win.json" $old.ok
    $p = Start-Process $old.path -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-' -PassThru
    if (-not $p.WaitForExit(240000)) { throw 'установщик прежней версии не завершился' }
    Start-Sleep -Seconds 5; KillAll
    Seed-State $data
    $st0 = ReadState
    'e2e-marker' | Set-Content (Join-Path $data 'e2e-marker.txt')
    $h0 = Get-AppHashes $app
    Rec 'R0b' "установлена $(Version), синтетический вход подложен (боевой вход не используется)" (((Version) -eq $script:OldVer) -and $st0 -and $st0.token) ("файлов $($h0.Count); " + ($st0 | ConvertTo-Json -Compress))
    $v0 = ConnectVpn
    Rec 'R0c' 'прежняя версия до обновления: VPN через собственный Xray работает' $v0.ok $v0.detail
    Rec 'R0d' 'синтетический вход не стёрт приложением при недоступном API' (SameState $st0 (ReadState)) ((ReadState) | ConvertTo-Json -Compress)

    # ── контроль: публичный установщик без исправления ──
    Breaks 'Unreadable'
    $codeC = RunSetup $old.path 'control'
    $backC = WaitProc 30
    Rec 'C1' "контроль: тихая установка сорвалась (код $codeC)" ($codeC -ne 0)
    Rec 'C2' "контроль (исходная ошибка): приложение само не вернулось — процессов $((Procs).Count)" (-not $backC) 'ожидаемо для установщика 1.10.0'
    KillAll

    # ── X: файл не читается — копию сделать нельзя: обновление не начинается, приложение не тронуто ──
    $codeX = RunSetup $new 'no-backup'
    $backX = WaitProc 40
    Start-Sleep -Seconds 6
    $clX = CmdLines
    Heal
    $diffX = @(Compare-Hashes $h0 (Get-AppHashes $app))
    $slX = SetupLog 'no-backup'
    Rec 'X1' "копию прежней версии сделать нельзя: обновление НЕ начато (код $codeX), файлы не тронуты (SHA-256), прежняя версия запущена" (($codeX -ne 0) -and ($slX -match 'Обновление не начато') -and ($diffX.Count -eq 0) -and $backX -and ($clX -match '--update-failed')) ("расхождений $($diffX.Count); $clX")
    KillAll

    # ── установщик ветки: файл читается, но не заменяется → установка срывается посередине → целостный откат ──
    Breaks 'Locked'
    $codeR = RunSetup $new 'rescue'
    $back = WaitProc 40
    Start-Sleep -Seconds 8
    $cl = CmdLines
    Heal          # запрет «W» включает SYNCHRONIZE — под ним файл нельзя даже прочитать для подсчёта суммы
    $h1 = Get-AppHashes $app
    $diff = @(Compare-Hashes $h0 $h1)
    $sl = SetupLog 'rescue'
    Rec 'R1' "тихая установка новой версии сорвалась посередине (код $codeR), копия была сделана" (($codeR -ne 0) -and ($sl -match 'копия прежней версии готова') -and ($sl -match 'возвращено файлов')) (($sl -split "`n" | Where-Object { $_ -match 'rollback:|rescue:' }) -join ' ; ')
    Rec 'R2' 'целостный откат: ВСЕ файлы приложения совпадают с прежней версией по SHA-256, копия .rollback убрана' (($diff.Count -eq 0) -and ((Version) -eq $script:OldVer) -and -not (Test-Path $bak)) ("расхождений $($diff.Count): " + (($diff | Select-Object -First 5) -join '; ') + "; версия $(Version)")
    Rec 'R3' 'запущена восстановленная прежняя версия из обычной папки (--update-failed)' ($back -and $cl -match '--update-failed' -and $cl -notmatch 'rollback') $cl
    $st1 = ReadState
    Rec 'R4' 'вход, ключ подписки, токен, Device ID, код доступа, узлы и файлы пользователя сохранились' ((SameState $st0 $st1) -and (Test-Path (Join-Path $data 'e2e-marker.txt'))) ($st1 | ConvertTo-Json -Compress)
    KillAll
    Heal
    $v1 = ConnectVpn
    Rec 'R5' 'восстановленная версия подключает VPN (собственный Xray)' $v1.ok $v1.detail

    # ── вернуть файл невозможно (имитация SC_E2E_RESTORE_FAIL): смешанная папка не запускается ──
    Breaks 'Locked'
    $env:SC_E2E_RESTORE_FAIL = '1'
    $codeF = RunSetup $new 'restore-fail'
    Remove-Item Env:SC_E2E_RESTORE_FAIL
    $backF = WaitProc 40
    Start-Sleep -Seconds 8
    $clF = CmdLines
    Heal
    $diffB = @(Compare-Hashes $h0 (Get-AppHashes $bak))
    Rec 'R6' "вернуть файлы не удалось (имитация): запущена целостная копия из .rollback, а не смешанная папка (код $codeF)" ($backF -and $clF -match 'Siberia Connect\.rollback\\SiberiaConnect\.exe') $clF
    Rec 'R7' 'копия .rollback целостна (SHA-256 всех файлов = прежняя версия), вход на месте' (($diffB.Count -eq 0) -and (SameState $st0 (ReadState))) ("расхождений $($diffB.Count)")
    KillAll
    Heal

    # ── причина устранена: следующая установка чинит папку из копии и обновляет ──
    $codeOk = RunSetup $new 'ok'
    $up = WaitProc 40
    Start-Sleep -Seconds 10
    $slOk = SetupLog 'ok'
    $st2 = ReadState
    Rec 'R8' "повторная установка (код $codeOk): папка восстановлена из копии, обновление установлено, копия убрана, вход сохранён" (($codeOk -eq 0) -and ($slOk -match 'копия прошлого сбоя') -and ((Version) -ne $script:OldVer) -and $up -and -not (Test-Path $bak) -and (SameState $st0 $st2)) ("версия $(Version); " + (($slOk -split "`n" | Where-Object { $_ -match 'rollback:' }) -join ' ; '))
    $v2 = ConnectVpn
    Rec 'R9' 'после обновления VPN подключается (собственный Xray)' $v2.ok $v2.detail
}
catch { Rec 'EXC' 'сбой сценария' $false ($_ | Out-String) }
finally {
    try { Heal } catch { }
    if (Test-Path $log) { Copy-Item $log "$Out\app.log" -ErrorAction SilentlyContinue }
    $fw = Join-Path $Out 'firewall-blocked.log'
    $hits = if (Test-Path $fw) { @(Select-String -Path $fw -Pattern 'DROP').Count } else { 0 }
    Rec 'I1' "попыток соединения с боевыми адресами, отклонённых брандмауэром: $hits" $true
    $results | ConvertTo-Json | Set-Content "$Out\rescue-results.json" -Encoding utf8
    $bad = @($results | Where-Object { -not $_.ok })
    Write-Output ('ИТОГ: проверок {0}, не прошли {1}' -f $results.Count, $bad.Count)
    if ($bad.Count) { exit 1 }
}
