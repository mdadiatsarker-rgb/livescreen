# language: PowerShell, file: install.ps1, target: Windows 11
# RemoteDesk installer:
#   - builds the agent exe if missing, writes config.json + server key
#   - registers agent + relay for silent autostart at logon (HKCU Run)
#   - opens the firewall port on private networks
#   - starts everything now and prints the phone URL
#
#   .\install.ps1                       local relay on :8443, random key
#   .\install.ps1 -Key mysecret123
#   .\install.ps1 -Port 9000
#   .\install.ps1 -RelayUrl ws://vps.example.com:8443/ws   (remote relay, no local one)
#   .\install.ps1 -Uninstall

param(
    [string]$Key = "",
    [int]$Port = 8443,
    [string]$RelayUrl = "",
    [switch]$NoRelay,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$root   = $PSScriptRoot
$dist   = Join-Path $root "dist"
$server = Join-Path $root "server"
$mobile = Join-Path $root "mobile"
$exe    = Join-Path $dist "RemoteDeskAgent.exe"
$node   = (Get-Command node -ErrorAction SilentlyContinue).Source
$runKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run"

function Write-Step($msg) { Write-Host "  -> $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  ok $msg" -ForegroundColor Green }

if ($Uninstall) {
    Write-Step "removing autostart entries"
    Remove-ItemProperty -Path $runKey -Name "RemoteDeskAgent" -ErrorAction SilentlyContinue
    Remove-ItemProperty -Path $runKey -Name "RemoteDeskRelay" -ErrorAction SilentlyContinue
    $vbs = Join-Path $server "relay-launcher.vbs"
    Remove-Item $vbs -ErrorAction SilentlyContinue
    Get-Process RemoteDeskAgent -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
        Where-Object { $_.CommandLine -like "*server.js*" -and $_.CommandLine -like "*remotedesk*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Write-Ok "uninstalled (files left in place)"
    exit 0
}

Write-Host ""
Write-Host "  RemoteDesk install" -ForegroundColor White
Write-Host "  ------------------" -ForegroundColor DarkGray

# ---------------------------------------------------------------- prerequisites

if (-not (Test-Path $exe)) {
    Write-Step "agent exe missing - publishing (needs .NET 9 SDK)"
    & dotnet publish (Join-Path $root "agent\agent.csproj") -c Release -o $dist | Out-Null
    if (-not (Test-Path $exe)) { throw "build failed: $exe not produced" }
}
if (-not $node) { throw "Node.js not found on PATH (needed to host the relay)" }
if (-not (Test-Path (Join-Path $server "node_modules\ws"))) {
    Write-Step "installing relay dependency (ws)"
    Push-Location $server; & npm install --no-audit --no-fund | Out-Null; Pop-Location
}

# ---------------------------------------------------------------- key + config

if (-not $Key) {
    $bytes = New-Object byte[] 9
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    $Key = [Convert]::ToBase64String($bytes).Replace("+","-").Replace("/","_").TrimEnd("=")
}
Set-Content -Path (Join-Path $server "key.txt") -Value $Key -NoNewline -Encoding ascii

$useLocalRelay = (-not $RelayUrl) -and (-not $NoRelay)
if (-not $RelayUrl) { $RelayUrl = "ws://127.0.0.1:$Port/ws" }

New-Item -ItemType Directory -Force -Path $dist | Out-Null
$cfg = [ordered]@{
    server   = $RelayUrl
    key      = $Key
    fps      = 12
    quality  = 55
    maxWidth = 1440
    monitor  = -1
}
$cfg | ConvertTo-Json | Set-Content -Path (Join-Path $dist "config.json") -Encoding utf8
Write-Ok "config written: $RelayUrl"

# ---------------------------------------------------------------- agent autostart

$agentCmd = "`"$exe`" --silent"
New-Item -Path $runKey -Force | Out-Null
Set-ItemProperty -Path $runKey -Name "RemoteDeskAgent" -Value $agentCmd
Write-Ok "agent autostart registered (HKCU Run -> RemoteDeskAgent)"

Get-Process RemoteDeskAgent -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Process -FilePath $exe -ArgumentList "--silent" -WindowStyle Hidden
Write-Ok "agent started"

# ---------------------------------------------------------------- relay autostart

if ($useLocalRelay) {
    $vbs = Join-Path $server "relay-launcher.vbs"
    $vbsBody = @"
Set sh = CreateObject("WScript.Shell")
sh.CurrentDirectory = "$server"
sh.Run """$node"" server.js", 0, False
"@
    Set-Content -Path $vbs -Value $vbsBody -Encoding ascii

    # kill any old relay on this port
    Get-CimInstance Win32_Process -Filter "Name='node.exe'" |
        Where-Object { $_.CommandLine -like "*server.js*" } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

    Set-ItemProperty -Path $runKey -Name "RemoteDeskRelay" -Value "wscript.exe //B `"$vbs`""
    Start-Process -FilePath "wscript.exe" -ArgumentList "//B", "`"$vbs`""
    Write-Ok "relay autostart registered + started on :$Port"

    # firewall (needs admin; non-fatal if it fails)
    try {
        Remove-NetFirewallRule -DisplayName "RemoteDesk Relay" -ErrorAction SilentlyContinue
        New-NetFirewallRule -DisplayName "RemoteDesk Relay" -Direction Inbound -Protocol TCP `
            -LocalPort $Port -Profile Private -Action Allow | Out-Null
        Write-Ok "firewall: inbound TCP $Port open on private networks"
    } catch {
        Write-Host "  !! firewall rule skipped (run an admin shell: New-NetFirewallRule -DisplayName 'RemoteDesk Relay' -Direction Inbound -Protocol TCP -LocalPort $Port -Profile Private -Action Allow)" -ForegroundColor Yellow
    }
} else {
    Remove-ItemProperty -Path $runKey -Name "RemoteDeskRelay" -ErrorAction SilentlyContinue
    Write-Ok "local relay not installed - agent points at $RelayUrl"
}

# ---------------------------------------------------------------- phone urls

Start-Sleep -Milliseconds 700
$ips = @(Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.IPAddress -notlike "127.*" -and $_.IPAddress -notlike "169.254.*" -and $_.IPAddress -ne "0.0.0.0" -and $_.PrefixOrigin -ne "WellKnown" } |
    Select-Object -ExpandProperty IPAddress -Unique)

Write-Host ""
Write-Host "  key       : $Key" -ForegroundColor White
if ($useLocalRelay) {
    Write-Host "  phone lan : http://$($ips[0]):$Port/" -ForegroundColor Green
    foreach ($ip in ($ips | Select-Object -Skip 1)) {
        Write-Host "              http://${ip}:$Port/" -ForegroundColor DarkGray
    }
    Write-Host "  phone wan : run  .\tunnel.ps1  for a public https url" -ForegroundColor DarkGray
} else {
    Write-Host "  phone     : open relay at $RelayUrl with key above" -ForegroundColor Green
}
Write-Host ""
Write-Host "  autostart : HKCU Run -> RemoteDeskAgent + RemoteDeskRelay" -ForegroundColor DarkGray
Write-Host "  uninstall : .\install.ps1 -Uninstall" -ForegroundColor DarkGray
Write-Host ""
