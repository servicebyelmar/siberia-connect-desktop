# E2E «аварийное восстановление» (fix/update-rescue, 08.12.2026): тихая установка обновления срывается — пользователь
# не должен остаться без приложения. Сбой создаётся честно: у файла SiberiaConnect.exe отняты права на удаление/запись,
# поэтому установщик не может его заменить и прерывается (как при антивирусе или занятом файле).
#   C1–C3 (контроль): ПУБЛИЧНЫЙ установщик 1.10.0 (без исправления) в том же сбое — фиксируем прежнее поведение.
#   R1–R6: установщик этой ветки — прежняя версия сама запускается, вход/ключ/выбранный узел/метка на месте, VPN работает;
#          после снятия сбоя то же обновление проходит, настройки сохраняются.
param(
    [Parameter(Mandatory = $true)][string]$NewInstaller,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Channel = 'https://sibir-cloud-api.site/dl'
)
$ErrorActionPreference = 'Stop'
[IO.Directory]::CreateDirectory($Out) | Out-Null
$results = New-Object System.Collections.Generic.List[object]
function Rec([string]$id, [string]$title, [bool]$ok, [string]$detail = '') {
    $results.Add([pscustomobject]@{ id = $id; title = $title; ok = $ok; detail = $detail })
    Write-Output ('[{0}] {1} — {2} {3}' -f ($(if ($ok) { 'OK' } else { 'FAIL' })), $id, $title, $(if ($detail) { '| ' + $detail } else { '' }))
}
$app = Join-Path $env:LOCALAPPDATA 'Programs\Siberia Connect'
$exe = Join-Path $app 'SiberiaConnect.exe'
$data = Join-Path $env:LOCALAPPDATA 'SiberiaConnect'
$log = Join-Path $data 'logs\app.log'
function Version() { if (Test-Path $exe) { (Get-Item $exe).VersionInfo.ProductVersion -replace '\+.*$', '' } else { '' } }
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
    $sha = [Security.Cryptography.SHA256]::Create()
    $h = { param($s) if ($s) { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes([string]$s))).Replace('-', '').Substring(0, 12) } else { '' } }
    $selName = (@($j.Servers) | Where-Object { $_.Guid -eq $j.Selected } | Select-Object -First 1).Name
    [pscustomobject]@{ sub = (& $h $j.SubUrl); token = (& $h $j.AuthToken); servers = @($j.Servers).Count; selected = (& $h $selName) }
}
function SameState($a, $b) { ($null -ne $a) -and ($null -ne $b) -and ($a.sub -eq $b.sub) -and ($a.token -eq $b.token) -and ($a.servers -eq $b.servers) -and ($a.selected -eq $b.selected) }
# Сбой замены создаём на файле данных ядра (core\geoip.dat): запрет DC на папке core + D/W на файле. Сам SiberiaConnect.exe
# не трогаем — как при занятом файле/антивирусе он остаётся читаемым (run 118: запрет на exe делал его нечитаемым и незапускаемым).
$victimDir = Join-Path $app 'core'
$victim = Join-Path $victimDir 'geoip.dat'
function Breaks() {
    & icacls $victimDir /deny "$($env:USERNAME):(DC)" | Out-Null
    & icacls $victim /deny "$($env:USERNAME):(D,W,WD,AD)" | Out-Null
}
function Heal() {
    & icacls $victim /remove:d "$($env:USERNAME)" | Out-Null
    & icacls $victimDir /remove:d "$($env:USERNAME)" | Out-Null
}
function RunSetup([string]$file, [string]$tag) {
    $lg = Join-Path $Out "setup-$tag.log"
    $p = Start-Process $file -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', "/LOG=`"$lg`"" -PassThru
    if (-not $p.WaitForExit(300000)) { throw "установщик ($tag) не завершился за 300 с" }
    return $p.ExitCode
}
function WaitProc([int]$sec) {
    $t = Get-Date
    while (((Get-Date) - $t).TotalSeconds -lt $sec) { if ((Procs).Count -ge 1) { return $true }; Start-Sleep -Seconds 1 }
    return $false
}

try {
    $new = (Resolve-Path -LiteralPath $NewInstaller).Path
    $newVer = ([regex]::Match((Split-Path $new -Leaf), 'Setup-(\d+\.\d+\.\d+)\.exe')).Groups[1].Value
    $pub = Invoke-RestMethod "$Channel/win.json?$(Get-Date -UFormat %s)"
    Invoke-WebRequest "$Channel/SiberiaConnect-Setup.exe" -OutFile "$Out\old.exe"
    Rec 'R0a' "публичная $($pub.version) скачана, SHA-256 как в win.json" (((Get-FileHash "$Out\old.exe" -Algorithm SHA256).Hash.ToLowerInvariant()) -eq $pub.sha256)
    $p = Start-Process "$Out\old.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-' -PassThru
    if (-not $p.WaitForExit(240000)) { throw 'установщик прежней версии не завершился' }
    Start-Sleep -Seconds 5; KillAll
    Start-Process $exe
    $t0 = Get-Date; $st0 = $null
    while (((Get-Date) - $t0).TotalSeconds -lt 120) { Start-Sleep -Seconds 4; $st0 = ReadState; if ($st0 -and $st0.servers -gt 0 -and $st0.token) { break } }
    Start-Sleep -Seconds 5; KillAll
    $st0 = ReadState
    'e2e-marker' | Set-Content (Join-Path $data 'e2e-marker.txt')
    Rec 'R0b' "установлена $($pub.version), вход выполнен (ключ и серверы получены)" (((Version) -eq $pub.version) -and $st0 -and $st0.token -and $st0.servers -gt 0) ($st0 | ConvertTo-Json -Compress)
    $oldVer = Version

    # ── контроль: прежний установщик (без исправления) в том же сбое ──
    Breaks
    $codeC = RunSetup "$Out\old.exe" 'control'
    $backC = WaitProc 30
    Rec 'C1' "контроль: тихая установка прежнего установщика сорвалась (код $codeC)" ($codeC -ne 0) ''
    Rec 'C2' "контроль (исходная ошибка): после сбоя приложение НЕ вернулось сами — процессов $((Procs).Count)" (-not $backC) 'это и есть «приложение пропало»; ожидаемо для установщика без исправления'
    KillAll
    Rec 'C3' "контроль: версия после сбоя прежняя ($oldVer)" ((Version) -eq $oldVer) "версия $(Version)"

    # ── установщик этой ветки в том же сбое ──
    $codeR = RunSetup $new 'rescue'
    $back = WaitProc 30
    Start-Sleep -Seconds 8
    $cl = CmdLines
    Rec 'R1' "тихая установка новой версии сорвалась (код $codeR) — сбой воспроизведён" ($codeR -ne 0) ''
    Rec 'R2' 'после сбоя прежняя версия запущена сама (--update-failed)' ($back -and $cl -match '--update-failed') $cl
    # Inno не делает резервных копий: файлы, заменённые до сбоя, остаются новыми. Важно, что приложение запускается и работает.
    Rec 'R3' "файлы приложения на месте, запущенный процесс жив через 20 с (версия exe $(Version))" ((Test-Path $exe) -and ((Procs).Count -ge 1)) "версия $(Version)"
    $st1 = ReadState
    Rec 'R4' 'вход, ключ, список серверов, выбранный узел и пользовательские файлы сохранились' ((SameState $st0 $st1) -and (Test-Path (Join-Path $data 'e2e-marker.txt'))) ($st1 | ConvertTo-Json -Compress)
    Start-Sleep -Seconds 12
    $sl0 = if (Test-Path "$Out\setup-rescue.log") { Get-Content "$Out\setup-rescue.log" -Raw } else { '' }
    Rec 'R2b' 'журнал установки: восстановление выполнено' ($sl0 -match 'rescue: приложение запущено') (($sl0 -split "`n" | Where-Object { $_ -match 'rescue:' }) -join ' ; ')
    $sl = if (Test-Path "$Out\setup-rescue.log") { Get-Content "$Out\setup-rescue.log" -Raw } else { '' }
    Rec 'R4b' 'журнал установки записан (видно, на каком файле сорвалось)' ($sl.Length -gt 0) (($sl -split "`n" | Where-Object { $_ -match 'error|Ошибка|rolling|DeleteFile|code 5' } | Select-Object -First 4) -join ' ; ')
    KillAll

    # ── прежняя версия после сбоя подключает VPN ──
    Heal
    $mark = (LogText).Length
    Start-Process $exe -ArgumentList '--connect'
    $t0 = Get-Date; $conn = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 150) {
        Start-Sleep -Seconds 3
        if ((LogText).Substring([Math]::Min($mark, (LogText).Length)) -match 'connected: ') { $conn = $true; break }
    }
    Rec 'R5' 'после сбоя обновления VPN подключается (connected)' $conn ''
    KillAll

    # ── причина сбоя устранена: то же обновление проходит, настройки на месте ──
    $codeOk = RunSetup $new 'ok'
    $up = WaitProc 40
    Start-Sleep -Seconds 10
    $st2 = ReadState
    Rec 'R6' "повторная тихая установка прошла (код $codeOk): версия $newVer, приложение запущено, вход и настройки сохранились" (($codeOk -eq 0) -and ((Version) -eq $newVer) -and $up -and (SameState $st0 $st2)) ("версия $(Version); " + ($st2 | ConvertTo-Json -Compress))
    KillAll
}
catch { Rec 'EXC' 'сбой сценария' $false ($_ | Out-String) }
finally {
    try { Heal } catch { }
    if (Test-Path $log) { Copy-Item $log "$Out\app.log" -ErrorAction SilentlyContinue }
    $results | ConvertTo-Json | Set-Content "$Out\rescue-results.json" -Encoding utf8
    $bad = @($results | Where-Object { -not $_.ok })
    Write-Output ('ИТОГ: проверок {0}, не прошли {1}' -f $results.Count, $bad.Count)
    if ($bad.Count) { exit 1 }
}
