# ИЗОЛИРОВАННЫЙ e2e (08.12.2026): боевые серверы закрыты (tests/e2e-common.ps1), прежняя публичная версия — из релиза GitHub
# (SHA-256 как в опубликованном win.json), вход синтетический, VPN — собственный Xray раннера.
# E2E на Windows-раннере: ПУБЛИЧНАЯ прежняя версия обновляется до собранной
# версии штатным механизмом — тихая установка поверх, как у пользователя. Манифест подписывается боевым ключом UPDATE_KEY (как в релизе),
# файлы отдаёт локальный сервер 127.0.0.1 (SC_UPDATE_BASE), поэтому боевой канал не затрагивается.
#   -NewInstaller   собранный SiberiaConnect-Setup-X.Y.Z.exe
#   -Out            каталог результатов
param(
    [Parameter(Mandatory = $true)][string]$NewInstaller,
    [Parameter(Mandatory = $true)][string]$Out,
    [string]$Channel = ''
)
$ErrorActionPreference = 'Stop'
[IO.Directory]::CreateDirectory($Out) | Out-Null
. (Join-Path $PSScriptRoot 'e2e-common.ps1')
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

    # ── изоляция и прежняя публичная версия (из релиза GitHub) ──
    $isoOk = Isolate $Out
    Rec 'I0' 'изоляция: боевые домены и адреса недоступны с раннера' $isoOk ((Get-Content (Join-Path $Out 'isolation.txt') -Raw) -replace "`r`n", ' ; ')
    $xr = Start-Xray (Join-Path $Out 'xray')
    $oldI = Get-OldInstaller $Out
    $pub = [pscustomobject]@{ version = $script:OldVer; sha256 = $script:OldSha }
    Rec 'W1' "публичная версия $($pub.version) взята из релиза GitHub, SHA-256 как в опубликованном win.json" $oldI.ok
    if ($pub.version -eq $newVer) { throw "публичная версия уже $newVer — обновлять нечего" }
    # без -Wait: установщик запускает приложение (nowait), и -Wait дожидался бы его потомков — ждём только сам установщик
    $ip = Start-Process $oldI.path -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-' -PassThru
    if (-not $ip.WaitForExit(240000)) { throw 'установщик прежней версии не завершился за 240 с' }
    Start-Sleep -Seconds 5; KillAll
    Rec 'W2' 'прежняя версия установлена' ((Version) -eq $pub.version) "установлена $(Version)"
    [IO.Directory]::CreateDirectory($data) | Out-Null
    'marker' | Set-Content (Join-Path $data 'e2e-marker.txt')

    # ── вход: СИНТЕТИЧЕСКИЙ (state.dat как у приложения) — гостевой аккаунт на боевом сервере не создаётся ──
    Add-Type -AssemblyName System.Security
    function ReadState() {
        $f = Join-Path $data 'state.dat'
        if (-not (Test-Path $f)) { return $null }
        $raw = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes($f), [Text.Encoding]::UTF8.GetBytes('SiberiaConnect.state.v1'), 'CurrentUser')
        $j = [Text.Encoding]::UTF8.GetString($raw) | ConvertFrom-Json
        $sha = [Security.Cryptography.SHA256]::Create()
        $h = { param($s) if ($s) { [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes([string]$s))).Replace('-', '').Substring(0, 12) } else { '' } }
        $selName = (@($j.Servers) | Where-Object { $_.Guid -eq $j.Selected } | Select-Object -First 1).Name
        [pscustomobject]@{ sub = (& $h $j.SubUrl); token = (& $h $j.AuthToken); servers = @($j.Servers).Count; selected = (& $h $selName); nets = if ($j.NetNodes) { @($j.NetNodes).Count } else { 0 } }
    }
    function SameStateW($a, $b) { ($null -ne $a) -and ($null -ne $b) -and ($a.sub -eq $b.sub) -and ($a.token -eq $b.token) -and ($a.selected -eq $b.selected) }
    Seed-State $data
    $st0 = ReadState
    $logLenBefore = (LogText).Length      # журнал прежней версии должен сохраниться и после обновления
    Rec 'W2b' 'синтетический вход подложен: токен, ключ подписки, два узла собственного Xray' ($st0 -and $st0.servers -eq 2 -and $st0.token) ($st0 | ConvertTo-Json -Compress)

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
    $st1 = ReadState
    Rec 'W5' 'вход, ключ и выбранный узел сохранились после обновления (ключ подписки, токен, список серверов, выбранный сервер)' (($null -ne $st1) -and ($st1.sub -eq $st0.sub) -and ($st1.token -eq $st0.token) -and ($st1.servers -eq $st0.servers) -and ($st1.selected -eq $st0.selected)) (($st1 | ConvertTo-Json -Compress))
    Rec 'W6' 'отметка попытки установки снята новой версией' (-not (Test-Path "$data\update-attempt.txt")) ''
    $logAfter = LogText
    Rec 'W5b' 'журнал прежней версии сохранился после обновления (не короче, чем до него)' ($logAfter.Length -ge $logLenBefore) "до $logLenBefore, после $($logAfter.Length) символов"
    Rec 'W7' 'в журнале прежней версии: подпись и SHA-256 проверены перед запуском установщика' ($logAfter -match 'подпись и SHA-256 верны, запускаю установщик') ''

    # ── повторный запуск: та же версия не предлагается снова ──
    KillAll
    $mark = (LogText).Length
    Start-Process $exe
    Start-Sleep -Seconds 30
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W8' 'повторный запуск: обновление не предлагается и не качается' (($tail -notmatch 'update: на сервере') -and ($tail -notmatch 'скачано') -and (Procs).Count -eq 1) ''
    $st2 = ReadState
    Rec 'W8b' 'после закрытия и повторного открытия вход и выбранный узел те же' (($null -ne $st2) -and ($st2.sub -eq $st0.sub) -and ($st2.token -eq $st0.token) -and ($st2.selected -eq $st0.selected)) (($st2 | ConvertTo-Json -Compress))
    KillAll

    # ── кнопка «Подключить» (то же действие, что запуск с --connect): VPN поднимается, узел запоминается для сети ──
    $mark = (LogText).Length
    Start-Process $exe -ArgumentList '--connect'
    $t0 = Get-Date; $conn = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 150) {
        Start-Sleep -Seconds 3
        $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
        if ($tail -match 'connected: ') { $conn = $true; break }
    }
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W8c' '«Подключить» работает: движок поднят, трафик прошёл через собственный Xray (connected)' ($conn -and (XrayAccepted) -gt 0) (($tail -split "
" | Where-Object { $_ -match 'auto:|connected:|connect:|start with' } | Select-Object -First 8) -join ' ; ')
    $stN = ReadState
    Rec 'W8d' 'узел запомнен для сети только после прохождения трафика (NetNodes)' ($conn -and $stN -and $stN.nets -ge 1) ("записей сети: $($stN.nets)")
    KillAll

    # ── «Автовыбор»: два сценария по журналу ──
    function RawState() {
        $raw = [Security.Cryptography.ProtectedData]::Unprotect([IO.File]::ReadAllBytes((Join-Path $data 'state.dat')), [Text.Encoding]::UTF8.GetBytes('SiberiaConnect.state.v1'), 'CurrentUser')
        [Text.Encoding]::UTF8.GetString($raw) | ConvertFrom-Json
    }
    function ConnectOnce([int]$timeout = 150) {
        KillAll
        $m = (LogText).Length
        Start-Process $exe -ArgumentList '--connect'
        $t = Get-Date
        while (((Get-Date) - $t).TotalSeconds -lt $timeout) {
            Start-Sleep -Seconds 3
            $x = (LogText).Substring([Math]::Min($m, (LogText).Length))
            if ($x -match 'connected: ' -or $x -match 'Не удалось подключиться') { break }
        }
        Start-Sleep -Seconds 4
        (LogText).Substring([Math]::Min($m, (LogText).Length))
    }
    $rs = RawState
    $saved = @($rs.NetNodes)[0]
    if ($saved) {
        $savedSrv = @($rs.Servers) | Where-Object { $_.Guid -eq $saved.Guid } | Select-Object -First 1
        if (-not $savedSrv) { $savedSrv = @($rs.Servers) | Where-Object { $_.Name -eq $saved.Name } | Select-Object -First 1 }   # GUID мог смениться — узел по названию
        $savedName = $savedSrv.Name
        # сценарий A: знакомая сеть — первым пробуется запомненный узел, без общего замера
        $logA = ConnectOnce
        $first = ($logA -split "`n" | Where-Object { $_ -match 'auto:|connected:|connect:' } | Select-Object -First 4) -join ' ; '
        Rec 'A1' "знакомая сеть: первым пробуется запомненный узел «$savedName»" ($logA -match [regex]::Escape("знакомая сеть — сразу пробую $savedName")) $first
        Rec 'A2' 'знакомая сеть: общего замера всех узлов нет (нет строки «auto: … мс»), подключение прошло' (($logA -notmatch 'auto: .* мс') -and ($logA -match "connected: $([regex]::Escape($savedName))")) ''
        # сценарий B: запомненный узел недоступен — останавливаем его Xray (адреса узлов — loopback, брандмауэр их не фильтрует)
        $node = if ($savedSrv.Uri -match ':10443') { 'A' } else { 'B' }
        $xr[$node] | Stop-Process -Force -ErrorAction SilentlyContinue
        try {
            $logB = ConnectOnce 240
            $rsB = RawState
            $newSaved = @($rsB.NetNodes)[0]
            $iFail = $logB.IndexOf('запомненный узел не заработал')
            $iConn = $logB.IndexOf('connected: ')
            $lines = ($logB -split "`n" | Where-Object { $_ -match 'auto:|connected:|connect:' } | Select-Object -First 6) -join ' ; '
            Rec 'B1' 'запомненный узел недоступен: клиент отказался от него и перешёл к следующему' (($iFail -ge 0) -and ($iConn -gt $iFail)) $lines
            $other = (@($rsB.Servers) | Where-Object { $_.Guid -eq $newSaved.Guid } | Select-Object -First 1).Name
            Rec 'B2' 'запись сети обновлена на другой узел только после прохождения трафика (connected → запись)' (($null -ne $newSaved) -and ($newSaved.Guid -ne $saved.Guid) -and ($iConn -gt 0)) "было «$savedName», стало «$other»"
        }
        finally { Restart-XrayNode $xr $node }
        KillAll
    }
    else { Rec 'A0' 'для сценариев «Автовыбора» нужна запись сети: её нет (трафик через туннель не прошёл)' $false '' }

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

    # ── новый механизм на заставке: «доступно обновление» → «Позже» ──
    # сервер отдаёт манифест более новой версии (подписан боевым ключом) и качает медленно — успеваем нажать «Позже»
    $srv2 = Join-Path $Out 'srv2'; [IO.Directory]::CreateDirectory($srv2) | Out-Null
    Copy-Item $new "$srv2\SiberiaConnect-Setup.exe"
    $fake = '99.0.0'
    $msg2 = [Text.Encoding]::ASCII.GetBytes("SiberiaConnect-Windows|$fake|$newSha")
    $sig2 = [Convert]::ToBase64String($ec.SignData($msg2, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence))
    [ordered]@{ version = $fake; sha256 = $newSha; sig = $sig2; size = (Get-Item $new).Length } | ConvertTo-Json | Set-Content "$srv2\win.json" -Encoding utf8NoBOM
    $py2 = Start-Process python -ArgumentList (Join-Path $PSScriptRoot 'slow_server.py'), $srv2, '8100' -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:8100/'
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $mark = (LogText).Length
    Start-Process $exe
    $later = $null; $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt 60 -and -not $later) {
        Start-Sleep -Seconds 1
        $pr = Procs
        if ($pr.Count -ge 1 -and $pr[0].MainWindowHandle -ne 0) {
            $root = [Windows.Automation.AutomationElement]::FromHandle($pr[0].MainWindowHandle)
            $cond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'splashLater')
            $later = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
        }
    }
    Rec 'W11a' 'доступно обновление: на заставке идёт загрузка и есть кнопка «Позже»' ($null -ne $later) ("{0:n0} с" -f ((Get-Date) - $t0).TotalSeconds)
    if ($later) {
        $later.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 5
        $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
        $inst = @(Get-Process -Name 'SiberiaConnect-Update' -ErrorAction SilentlyContinue)
        Rec 'W11b' '«Позже»: загрузка прервана, установщик не запущен, приложение работает' (($tail -match 'загрузка отменена') -and $inst.Count -eq 0 -and (Procs).Count -eq 1 -and -not (Test-Path (Join-Path $env:TEMP 'SiberiaConnect-Update.exe'))) ''
        $cond2 = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'splashLater')
        $root2 = [Windows.Automation.AutomationElement]::FromHandle((Procs)[0].MainWindowHandle)
        Start-Sleep -Seconds 3
        Rec 'W11c' '«Позже»: заставка закрылась (кнопки больше нет), версия не предлагается повторно в этом сеансе' ($null -eq $root2.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond2)) ''
    }
    KillAll
    $py2 | Stop-Process -Force -ErrorAction SilentlyContinue

    # ── 1.10.1: запасной адрес (RU-зеркало). Основной недоступен → канал с запасного (медленный — успеваем «Позже») ──
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:9/,http://127.0.0.1:8100/'
    $py2 = Start-Process python -ArgumentList (Join-Path $PSScriptRoot 'slow_server.py'), $srv2, '8100' -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    $mark = (LogText).Length
    Start-Process $exe
    $later = $null; $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt 60 -and -not $later) {
        Start-Sleep -Seconds 1
        $pr = Procs
        if ($pr.Count -ge 1 -and $pr[0].MainWindowHandle -ne 0) {
            $root = [Windows.Automation.AutomationElement]::FromHandle($pr[0].MainWindowHandle)
            $cond = New-Object Windows.Automation.PropertyCondition([Windows.Automation.AutomationElement]::AutomationIdProperty, 'splashLater')
            $later = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
        }
    }
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W12' 'основной адрес недоступен: канал прочитан с запасного (RU-зеркало), идёт загрузка обновления' (($tail -match 'канал прочитан с запасного адреса') -and ($null -ne $later)) (($tail -split "`n" | Where-Object { $_ -match 'update' } | Select-Object -First 4) -join ' ; ')
    if ($later) { $later.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Seconds 3 }
    KillAll
    $py2 | Stop-Process -Force -ErrorAction SilentlyContinue

    # ── основной отдаёт испорченный установщик → проверка SHA-256 его отвергает, установщик берётся с запасного и ставится ──
    $srvBad = Join-Path $Out 'srvbad'; [IO.Directory]::CreateDirectory($srvBad) | Out-Null
    Copy-Item "$srv2\win.json" "$srvBad\win.json"
    $bytes = [IO.File]::ReadAllBytes($new); $bytes[$bytes.Length - 100] = $bytes[$bytes.Length - 100] -bxor 0xFF
    [IO.File]::WriteAllBytes("$srvBad\SiberiaConnect-Setup.exe", $bytes)
    $pyBad = Start-Process python -ArgumentList '-m', 'http.server', '8102', '--bind', '127.0.0.1', '--directory', $srvBad -PassThru -WindowStyle Hidden
    $pyOk = Start-Process python -ArgumentList '-m', 'http.server', '8103', '--bind', '127.0.0.1', '--directory', $srv2 -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    Remove-Item "$data\update-attempt.txt" -ErrorAction SilentlyContinue
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:8102/,http://127.0.0.1:8103/'
    $stB = ReadState
    $mark = (LogText).Length
    Start-Process $exe
    $t0 = Get-Date; $okInst = $false
    while (((Get-Date) - $t0).TotalSeconds -lt 180) {
        Start-Sleep -Seconds 3
        $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
        if ($tail -match 'подпись и SHA-256 верны, запускаю установщик') { $okInst = $true; break }
    }
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    Rec 'W13a' 'испорченный установщик с основного адреса отвергнут (SHA-256), взят с запасного и проверен' ($okInst -and ($tail -match 'SHA-256 не совпал') -and ($tail -match 'пробую следующий адрес')) (($tail -split "`n" | Where-Object { $_ -match 'update' } | Select-Object -First 6) -join ' ; ')
    $back = $false; $t0 = Get-Date
    while (((Get-Date) - $t0).TotalSeconds -lt 120) { Start-Sleep -Seconds 3; if (((Get-Process -Name 'SiberiaConnect-Update' -ErrorAction SilentlyContinue).Count -eq 0) -and (Procs).Count -ge 1) { $back = $true; break } }
    Start-Sleep -Seconds 8
    Rec 'W13b' 'тихая установка с запасного адреса завершилась, приложение снова запущено, вход и узел те же' ($back -and (SameStateW $stB (ReadState))) ''
    KillAll
    $pyBad, $pyOk | Stop-Process -Force -ErrorAction SilentlyContinue

    # ── W14: подпись манифеста чужим ключом (на основном И на запасном адресе) — обновление не ставится ──
    $srvEvil = Join-Path $Out 'srvevil'; [IO.Directory]::CreateDirectory($srvEvil) | Out-Null
    Copy-Item $new "$srvEvil\SiberiaConnect-Setup.exe"
    $evil = [System.Security.Cryptography.ECDsa]::Create([System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    $msgE = [Text.Encoding]::ASCII.GetBytes("SiberiaConnect-Windows|99.0.1|$newSha")
    $sigE = [Convert]::ToBase64String($evil.SignData($msgE, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.DSASignatureFormat]::Rfc3279DerSequence))
    [ordered]@{ version = '99.0.1'; sha256 = $newSha; sig = $sigE; size = (Get-Item $new).Length } | ConvertTo-Json | Set-Content "$srvEvil\win.json" -Encoding utf8NoBOM
    $pyE1 = Start-Process python -ArgumentList '-m', 'http.server', '8104', '--bind', '127.0.0.1', '--directory', $srvEvil -PassThru -WindowStyle Hidden
    $pyE2 = Start-Process python -ArgumentList '-m', 'http.server', '8105', '--bind', '127.0.0.1', '--directory', $srvEvil -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
    Remove-Item "$data\update-attempt.txt" -ErrorAction SilentlyContinue
    $env:SC_UPDATE_BASE = 'http://127.0.0.1:8104/,http://127.0.0.1:8105/'
    $verBefore = Version
    $mark = (LogText).Length
    Start-Process $exe
    Start-Sleep -Seconds 25
    $tail = (LogText).Substring([Math]::Min($mark, (LogText).Length))
    $inst = @(Get-Process -Name 'SiberiaConnect-Update' -ErrorAction SilentlyContinue)
    Rec 'W14' 'манифест с подписью чужим ключом отвергнут: установщик не скачан и не запущен, версия прежняя' (($tail -match 'не прошла проверку') -and ($tail -notmatch 'запускаю установщик') -and $inst.Count -eq 0 -and ((Version) -eq $verBefore)) (($tail -split "`n" | Where-Object { $_ -match 'update' } | Select-Object -First 3) -join ' ; ')
    KillAll
    $pyE1, $pyE2, $py | Stop-Process -Force -ErrorAction SilentlyContinue
}
catch { Rec 'EXC' 'сбой сценария' $false ($_ | Out-String) }
finally {
    $env:SC_UPDATE_BASE = $null
    if (Test-Path $log) { Copy-Item $log "$Out\app.log" -ErrorAction SilentlyContinue }
    $fw = Join-Path $Out 'firewall-blocked.log'
    $hits = if (Test-Path $fw) { @(Select-String -Path $fw -Pattern 'DROP').Count } else { 0 }
    Rec 'I1' "попыток соединения с боевыми адресами, отклонённых брандмауэром: $hits" $true
    $results | ConvertTo-Json | Set-Content "$Out\results.json" -Encoding utf8
    $bad = @($results | Where-Object { -not $_.ok })
    Write-Output ('ИТОГ: проверок {0}, не прошли {1}' -f $results.Count, $bad.Count)
    if ($bad.Count) { exit 1 }
}
