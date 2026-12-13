# CI-проверки собранного SiberiaConnect.exe на одноразовом Windows без боевого API и изменения маршрутов.
#   1) --selftest без SC_INSTANCE: конфиги движков, резервная копия, прежние имена мьютекса/события и путь профиля.
#   2) --selftest с SC_INSTANCE: суффиксы имён и профиля, запреты режима экземпляра.
#   3) --selftest-api: разбор сохранённого ответа nodes/rank и сбои рейтинга на локальном сервере 127.0.0.1.
#   4) --selftest-telemetry: фильтр ложных срабатываний телеметрии, дедупликация, очистка лога (чистая логика, без сети).
# Профили экземпляров пишутся только в -Work. Сценарий 4 (физический разрыв линка) здесь не проверяется — только стенд (tests/STAND-4.md).
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [Parameter(Mandatory = $true)][string]$Work
)
$ErrorActionPreference = 'Stop'
$Exe = (Resolve-Path -LiteralPath $Exe).Path
$fixture = Join-Path $PSScriptRoot 'fixtures\rank-ok.json'
$expectedFixtureSha = '92280CA23513A8BC52F0E5E2577A37CE1C6EE8897982BD05956F3C648A3823D2'
if ((Get-FileHash -LiteralPath $fixture -Algorithm SHA256).Hash -ne $expectedFixtureSha) { throw 'rank-ok.json не совпадает с записанным ответом сервера (SHA256)' }
[IO.Directory]::CreateDirectory($Work) | Out-Null
$failed = New-Object System.Collections.Generic.List[string]

function Invoke-Mode([string]$Name, [string[]]$Arguments, [hashtable]$Env, [string[]]$MustExist, [string]$MustContain) {
    $out = Join-Path $Work ('out-' + $Name)
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    $saved = @{}
    foreach ($k in 'SC_INSTANCE', 'SC_DATA_ROOT', 'SC_API_BASE') { $saved[$k] = [Environment]::GetEnvironmentVariable($k); [Environment]::SetEnvironmentVariable($k, $null) }
    foreach ($k in $Env.Keys) { [Environment]::SetEnvironmentVariable($k, $Env[$k]) }
    try {
        $argList = @($Arguments[0], ('"' + $out + '"')) + @($Arguments | Select-Object -Skip 1 | ForEach-Object { '"' + $_ + '"' })
        $p = Start-Process -FilePath $Exe -ArgumentList $argList -PassThru
        if (-not $p.WaitForExit(180000)) { $p.Kill(); throw "${Name}: таймаут 180 с" }
        if ($p.ExitCode -ne 0) { throw "${Name}: код выхода $($p.ExitCode)" }
    }
    finally { foreach ($k in $saved.Keys) { [Environment]::SetEnvironmentVariable($k, $saved[$k]) } }
    if (Test-Path -LiteralPath (Join-Path $out 'error.txt')) { throw ("${Name}: " + (Get-Content -LiteralPath (Join-Path $out 'error.txt') -Raw)) }
    foreach ($f in $MustExist) { if (-not (Test-Path -LiteralPath (Join-Path $out $f))) { throw "${Name}: нет файла $f" } }
    if ($MustContain) {
        $text = Get-Content -LiteralPath (Join-Path $out $MustContain.Split('|')[0]) -Raw
        if ($text -notmatch [regex]::Escape($MustContain.Split('|')[1])) { throw "${Name}: в $($MustContain.Split('|')[0]) нет «$($MustContain.Split('|')[1])»" }
    }
    $minimums = @{ 'selftest-api' = 62; 'selftest-update' = 57; 'selftest-telemetry' = 39 }
    if ($minimums.ContainsKey($Name)) {
        $report = ($Name -replace '^selftest-', '') + '-ok.txt'
        $count = @(Get-Content -LiteralPath (Join-Path $out $report) | Where-Object { $_ -match '^(ok:|PASS )' }).Count
        $minimum = $minimums[$Name]
        if ($count -lt $minimum) { throw "Неполный набор: $Name ($count из $minimum)" }
        Write-Output "$Name assertions: $count"
    }
    Write-Output "PASS $Name"
}

function Test-Step([string]$Name, [scriptblock]$Body) {
    try { & $Body } catch { $failed.Add($Name); Write-Output "FAIL $Name :: $($_.Exception.Message)" }
}

$common = @('backup-ok.txt', 'proxy-plan-ok.txt', 'tun.json', 'xray-reality.json', 'xray-xhttp.json', 'xray-tun.json', 'xray-probe.json')
Test-Step 'selftest-default' { Invoke-Mode 'selftest-default' @('--selftest') @{} ($common + 'instance-default-ok.txt') $null }
Test-Step 'selftest-instance' { Invoke-Mode 'selftest-instance' @('--selftest') @{ SC_INSTANCE = 'ci-a'; SC_DATA_ROOT = (Join-Path $Work 'data') } ($common + 'instance-ok.txt') 'instance-ok.txt|ci-a' }
Test-Step 'selftest-api' { Invoke-Mode 'selftest-api' @('--selftest-api', $fixture) @{ SC_INSTANCE = 'ci-api'; SC_DATA_ROOT = (Join-Path $Work 'data') } @('api-ok.txt') 'api-ok.txt|done' }

Test-Step 'selftest-telemetry' { Invoke-Mode 'selftest-telemetry' @('--selftest-telemetry') @{} @('telemetry-ok.txt') $null }
# канал обновлений на локальном сервере, защита от повторной установки, ключ сети и память узла (без SC_INSTANCE: нужны общие пути обновления)
Test-Step 'selftest-update' { $env:SC_ALLOW_SELFTEST = '1'; try { Invoke-Mode 'selftest-update' @('--selftest-update') @{} @('update-ok.txt') $null } finally { Remove-Item Env:SC_ALLOW_SELFTEST -ErrorAction SilentlyContinue } }

# Windows CI: реальная форма из проекта в изолированном профиле и WebView2 с синтетической страницей.
# Отдельный проект тестов не входит в поставку. Локально включается явно на одноразовом стенде.
if ($env:GITHUB_ACTIONS -eq 'true' -or $env:SC_NATIVE_SMOKE -eq '1') {
    Test-Step 'selftest-webview2' {
        $project = Join-Path $PSScriptRoot 'WebView2Smoke\WebView2Smoke.csproj'
        $version = (Get-Content (Join-Path $PSScriptRoot '..\VERSION') -Raw).Trim()
        dotnet build $project -c Release "-p:Version=$version" -warnaserror:MSB3277
        if ($LASTEXITCODE -ne 0) { throw 'Ошибка сборки теста WebView2' }
        & (Join-Path $PSScriptRoot 'WebView2Smoke\bin\Release\net8.0-windows\win-x64\WebView2Smoke.exe')
        if ($LASTEXITCODE -ne 0) { throw "WebView2: код выхода $LASTEXITCODE" }
        Write-Output 'PASS selftest-webview2'
    }
}

# Одноразовая проверка кандидата: только test черновика #7 в исходном репозитории.
if ($env:GITHUB_JOB -eq 'test' -and $env:GITHUB_EVENT_NAME -eq 'pull_request' -and
    $env:GITHUB_REF -eq 'refs/pull/7/merge' -and $env:GITHUB_REPOSITORY -eq 'servicebyelmar/siberia-connect-desktop' -and
    $env:GITHUB_HEAD_REF -eq 'stabilization/windows' -and $env:GITHUB_BASE_REF -eq 'main') {
    $change = (Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json).pull_request
    if ($change.draft -eq $true -and $change.head.repo.full_name -eq $env:GITHUB_REPOSITORY) {
        Test-Step 'selftest-loopback' {
            python (Join-Path $PSScriptRoot 'LoopbackSmoke\run.py') (Join-Path $Work 'out-selftest-default\tun.json')
            if ($LASTEXITCODE -ne 0) { throw 'Изолированное подключение не прошло' }
            Write-Output 'PASS selftest-loopback'
        }
        Test-Step 'selftest-rollback' {
            python (Join-Path $PSScriptRoot 'LoopbackSmoke\rollback.py')
            if ($LASTEXITCODE -ne 0) { throw 'Изолированный откат не прошёл' }
            Write-Output 'PASS selftest-rollback'
        }
        Test-Step 'selftest-profile-migration' {
            python (Join-Path $PSScriptRoot 'LoopbackSmoke\migration.py')
            if ($LASTEXITCODE -ne 0) { throw 'Переход профиля между версиями не прошёл' }
            Write-Output 'PASS selftest-profile-migration'
        }
    }
}

if ($failed.Count) { Write-Output ('FAILED: ' + ($failed -join ', ')); exit 1 }
Write-Output 'ALL PASSED'
