# E2E на Windows-раннере: ПУБЛИЧНАЯ прежняя версия (установщик с боевого адреса, SHA-256 сверяется с win.json) обновляется до собранной
# версии штатным механизмом — тихая установка поверх, как у пользователя. Манифест подписывается боевым ключом UPDATE_KEY (как в релизе),
# файлы отдаёт локальный сервер 127.0.0.1 (SC_UPDATE_BASE), поэтому боевой канал не затрагивается.
#   -NewInstaller   собранный SiberiaConnect-Setup-X.Y.Z.exe
#   -Out            каталог результатов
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

try {
    $new = (Resolve-Path -LiteralPath $NewInstaller).Path
    $newVer = ([regex]::Match((Split-Path $new -Leaf), 'Setup-(\d+\.\d+\.\d+)\.exe')).Groups[1].Value
    $newSha = (Get-FileHash $new -Algorithm SHA256).Hash.ToLowerInvariant()

    # ── прежняя публичная версия ──
    $pub = Invoke-RestMethod "$Channel/win.json?$(Get-Date -UFormat %s)"
    Invoke-WebRequest "$Channel/SiberiaConnect-Setup.exe" -OutFile "$Out\old.exe"
    $oldSha = (Get-FileHash "$Out\old.exe" -Algorithm SHA256).Hash.ToLowerInvariant()
    Rec 'W1' "публичная версия $($pub.version) скачана, SHA-256 как в win.json" ($oldSha -eq $pub.sha256) "sha $($oldSha.Substring(0,12))"
    if ($pub.version -eq $newVer) { throw "публичная версия уже $newVer — обновлять нечего" }
    Start-Process "$Out\old.exe" -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-' -Wait
    Start-Sleep -Seconds 5; KillAll
    Rec 'W2' 'прежняя версия установлена' ((Version) -eq $pub.version) "установлена $(Version)"
    [IO.Directory]::CreateDirectory($data) | Out-Null
    'marker' | Set-Content (Join-Path $data 'e2e-marker.txt')
    $stateBefore = if (Test-Path "$data\state.dat") { (Get-FileHash "$data\state.dat").Hash } else { '' }

    # ── манифест нового релиза: подпись боевым ключом, как в шаге «Sign update» ──
    $srv = Join-Path $Out 'srv'; [IO.Directory]::CreateDirectory($srv) | Out-Null
    Copy-Item $new "$srv\SiberiaConnect-Setup.exe"
    $ec = [System.Security.Cryptography.ECDsa]::Create(); $ec.ImportFromPem($env:UPDATE_KEY)
    $msg = [Text.Encoding]::ASCII.GetBytes("SiberiaConnect-Windows|$newVer|$newSha")
    $sig = [Convert]::ToBase64String($ec.SignData($msg, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence))
    [ordered]@{ version = $newVer; sha256 = $newSha; sig = $sig; size = (Get-Item $new).Length } | ConvertTo-Json | Set-Content "$srv\win.json" -Encoding utf8NoBOM
    $py = Start-Process python -ArgumentList '-m', 'http.server', '8099', '--bind', '127.0.0.1', '--directory', $srv -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:8099/'

    # ── обновление штатным механизмом прежней версии (окно в трее: тихая установка, затем новая версия сама открывается) ──
    Start-Process $exe -ArgumentList '--autostart'
    $t0 = Get-Date; $done = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 240) {
        Start-Sleep -Seconds 3
        if ((Version) -eq $newVer -and (Procs).Count -ge 1) { $done = $true; break }
    }
    Start-Sleep -Seconds 12
    Rec 'W3' "прежняя $($pub.version) обновилась до $newVer штатным механизмом" $done ("за {0:n0} с; версия {1}" -f ((Get-Date) - $t0).TotalSeconds, (Version))
    $p = Procs
    Rec 'W4' 'новая версия открыта ровно один раз (один процесс)' ($p.Count -eq 1) "процессов: $($p.Count)"
    Rec 'W5' 'данные на месте (метка и состояние профиля)' ((Test-Path "$data\e2e-marker.txt") -and ($stateBefore -eq '' -or (Test-Path "$data\state.dat"))) ''
    Rec 'W6' 'отметка попытки установки снята новой версией' (-not (Test-Path "$data\update-attempt.txt")) ''
    $logAfter = LogText
    Rec 'W7' 'в журнале прежней версии: подпись и SHA-256 проверены перед запуском установщика' ($logAfter -match 'подпись и SHA-256 верны, запускаю установщик') ''

    # ── повторный запуск: та же версия не предлагается снова ──
    KillAll
    $mark = (LogText).Length
    Start-Process $exe
    Start-Sleep -Seconds 30
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W8' 'повторный запуск: обновление не предлагается и не качается' (($tail -notmatch 'update: на сервере') -and ($tail -notmatch 'скачано') -and (Procs).Count -eq 1) ''
    KillAll

    # ── запуск без интернета: сервер обновлений недоступен ──
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:9/'
    $mark = (LogText).Length
    $t0 = Get-Date
    Start-Process $exe
    $win = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 20) {
        Start-Sleep -Milliseconds 500
        $pr = Procs
        if ($pr.Count -ge 1 -and $pr[0].MainWindowHandle -ne 0) { $win = $true; break }
    }
    Rec 'W9' 'запуск без доступа к серверу обновлений: окно открывается, заставка не зависает' $win ("{0:n1} с" -f ((Get-Date) - $t0).TotalSeconds)
    Start-Sleep -Seconds 6
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W10' 'в журнале: проверка при запуске не удалась, приложение продолжило работу' ($tail -match 'update check') ''
    KillAll
    $py | Stop-Process -Force -ErrorAction SilentlyContinue
}
catch { Rec 'EXC' 'сбой сценария' $false ($_ | Out-String) }
finally {
    $env:SC_UPDATE_BASE = $null
    if (Test-Path $log) { Copy-Item $log "$Out\app.log" -ErrorAction SilentlyContinue }
    $results | ConvertTo-Json | Set-Content "$Out\results.json" -Encoding utf8
    $bad = @($results | Where-Object { -not $_.ok })
    Write-Output ('ИТОГ: проверок {0}, не прошли {1}' -f $results.Count, $bad.Count)
    if ($bad.Count) { exit 1 }
}
