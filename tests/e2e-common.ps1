# Общее для ИЗОЛИРОВАННЫХ e2e (08.12.2026): боевые серверы не используются.
#  • Isolate: наши домены → 0.0.0.0 (hosts), боевые адреса закрыты брандмауэром (с журналом попыток), проверка недоступности.
#  • Start-Xray: собственный Xray раннера — два узла VLESS (127.0.0.1:10443 «E2E A», :10444 «E2E B»).
#  • Seed-State: синтетический «вход» в state.dat (DPAPI, как у приложения): токен, ключ подписки, Device ID, два узла.
#  • Get-AppHashes: SHA-256 всех файлов приложения (без unins*) — проверка целостности версии.
$script:Domains = @('sibirapp.duckdns.org', 'sibir-cloud-api.site', 'sibir-cloud-api.ru', 'www.sibir-cloud-api.ru', 'snezhnet.duckdns.org')
$script:VlessId = '6f0c1a2e-0000-4000-8000-00000000e2e0'

function Isolate([string]$Out) {
    $ips = New-Object System.Collections.Generic.HashSet[string]
    '148.135.184.165', '77.105.147.106' | ForEach-Object { [void]$ips.Add($_) }
    foreach ($d in $script:Domains) {
        try { Resolve-DnsName $d -Server 8.8.8.8 -Type A -ErrorAction Stop | Where-Object { $_.IPAddress } | ForEach-Object { [void]$ips.Add($_.IPAddress) } } catch { }
    }
    $list = @($ips)
    New-NetFirewallRule -DisplayName 'sc-e2e-block-prod' -Direction Outbound -RemoteAddress $list -Action Block | Out-Null
    $fwLog = Join-Path $Out 'firewall-blocked.log'
    Set-NetFirewallProfile -All -LogBlocked True -LogFileName $fwLog -LogMaxSizeKilobytes 16384
    $hosts = "$env:SystemRoot\System32\drivers\etc\hosts"
    $script:Domains | ForEach-Object { Add-Content $hosts "0.0.0.0 $_" }
    ipconfig /flushdns | Out-Null
    $reach = @()
    foreach ($d in $script:Domains) {
        try { Invoke-WebRequest "https://$d/" -TimeoutSec 5 -UseBasicParsing | Out-Null; $reach += $d } catch { }
    }
    foreach ($ip in $list) {
        try { $c = New-Object Net.Sockets.TcpClient; $t = $c.ConnectAsync($ip, 443); if ($t.Wait(4000) -and $c.Connected) { $reach += $ip }; $c.Close() } catch { }
    }
    "боевые адреса закрыты: $($list -join ', ')`r`nнаши домены → 0.0.0.0: $($script:Domains -join ', ')`r`nдоступны после изоляции: $(if ($reach) { $reach -join ', ' } else { 'нет' })" |
        Set-Content (Join-Path $Out 'isolation.txt') -Encoding utf8
    return ($reach.Count -eq 0)
}

function Start-Xray([string]$Dir) {
    [IO.Directory]::CreateDirectory($Dir) | Out-Null
    $zip = Join-Path $Dir 'xray.zip'
    Invoke-WebRequest 'https://github.com/XTLS/Xray-core/releases/latest/download/Xray-windows-64.zip' -OutFile $zip -UseBasicParsing
    Expand-Archive $zip -DestinationPath (Join-Path $Dir 'bin') -Force
    $exe = Join-Path $Dir 'bin\xray.exe'
    $procs = @{}
    foreach ($n in @(@{ name = 'A'; port = 10443 }, @{ name = 'B'; port = 10444 })) {
        $log = (Join-Path $Dir "access-$($n.name).log") -replace '\\', '/'
        $cfg = @{ log = @{ access = $log; loglevel = 'warning' }; inbounds = @(@{ port = $n.port; listen = '127.0.0.1'; protocol = 'vless';
                    settings = @{ clients = @(@{ id = $script:VlessId }); decryption = 'none' }; streamSettings = @{ network = 'tcp' } });
                  outbounds = @(@{ protocol = 'freedom' }) } | ConvertTo-Json -Depth 8
        $cf = Join-Path $Dir "xray-$($n.name).json"; $cfg | Set-Content $cf -Encoding ascii
        $procs[$n.name] = Start-Process $exe -ArgumentList 'run', '-c', $cf -PassThru -WindowStyle Hidden
    }
    Start-Sleep -Seconds 2
    $script:XrayDir = $Dir; $script:XrayExe = $exe
    return $procs
}

function Restart-XrayNode([hashtable]$procs, [string]$name) {
    $procs[$name] = Start-Process $script:XrayExe -ArgumentList 'run', '-c', (Join-Path $script:XrayDir "xray-$name.json") -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 2
}

function XrayAccepted() {
    $n = 0
    foreach ($f in Get-ChildItem (Join-Path $script:XrayDir 'access-*.log') -ErrorAction SilentlyContinue) { $n += @(Select-String -Path $f.FullName -Pattern 'accepted').Count }
    return $n
}

function Seed-State([string]$Data) {
    Add-Type -AssemblyName System.Security
    [IO.Directory]::CreateDirectory($Data) | Out-Null
    $st = [ordered]@{
        SubUrl = 'https://sibirapp.duckdns.org/sub/e2e-iso-synthetic'
        Servers = @(
            [ordered]@{ Guid = 'e2e-a'; Name = 'E2E A'; Uri = "vless://$($script:VlessId)@127.0.0.1:10443?encryption=none&type=tcp&security=none#E2E%20A" },
            [ordered]@{ Guid = 'e2e-b'; Name = 'E2E B'; Uri = "vless://$($script:VlessId)@127.0.0.1:10444?encryption=none&type=tcp&security=none#E2E%20B" })
        Selected = 'e2e-a'; AutoSelect = $true; AutoUpdate = $true
        InstallSecret = 'e2e-secret-synthetic'; AuthToken = 'e2e-token-synthetic'; AutoRegDone = $true; TokenFromInstall = $true
        LoginCode = 'SC-E2E-ISO'; DeviceId = 'e2e-device-synthetic'
    }
    $json = $st | ConvertTo-Json -Depth 6
    $enc = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($json), [Text.Encoding]::UTF8.GetBytes('SiberiaConnect.state.v1'), 'CurrentUser')
    [IO.File]::WriteAllBytes((Join-Path $Data 'state.dat'), $enc)
}

function Get-AppHashes([string]$Dir) {
    $h = @{}
    if (-not (Test-Path $Dir)) { return $h }
    Get-ChildItem $Dir -Recurse -File | Where-Object { $_.Name -notlike 'unins*' } | ForEach-Object {
        $k = $_.FullName.Substring($Dir.Length).TrimStart('\')
        try {
            # открываем с общим доступом (файл может держать запущенное приложение)
            $fs = [IO.File]::Open($_.FullName, 'Open', 'Read', 'ReadWrite, Delete')
            try { $h[$k] = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash($fs)).Replace('-', '') } finally { $fs.Dispose() }
        }
        catch { $h[$k] = 'НЕ ЧИТАЕТСЯ: ' + $_.Exception.Message }
    }
    return $h
}

function Compare-Hashes($a, $b) {
    $diff = @()
    foreach ($k in $a.Keys) { if (-not $b.ContainsKey($k)) { $diff += "нет $k" } elseif ($a[$k] -ne $b[$k]) { $diff += "изменён $k" } }
    foreach ($k in $b.Keys) { if (-not $a.ContainsKey($k)) { $diff += "лишний $k" } }
    return $diff
}

# прежняя публичная версия — из релиза GitHub (не с боевого сервера); сумма — как в опубликованном win.json
$script:OldVer = '1.10.0'
$script:OldSha = '93a13df1f1d1dd8c38d98cc7b02655eb715b9ab6b34623d8d483060cfb9e743f'
function Get-OldInstaller([string]$Out) {
    $f = Join-Path $Out 'old.exe'
    Invoke-WebRequest "https://github.com/servicebyelmar/siberia-connect-desktop/releases/download/v$($script:OldVer)/SiberiaConnect-Setup-$($script:OldVer).exe" -OutFile $f -UseBasicParsing
    return @{ path = $f; ok = ((Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant() -eq $script:OldSha) }
}
