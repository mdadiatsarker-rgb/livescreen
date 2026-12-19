# language: PowerShell, file: tunnel.ps1, target: Windows 11
# RemoteDesk WAN access: exposes the local relay on :8443 through a Cloudflare
# quick tunnel (https://<random>.trycloudflare.com) so the phone can connect
# from outside the LAN. Downloads cloudflared once into server\bin\.
#
#   .\tunnel.ps1
#   .\tunnel.ps1 -Port 8443
#
# Keep this window open while you need remote access; Ctrl+C closes the tunnel.
# Media note: WebRTC negotiates over the tunnel's WebSocket signaling and then
# streams direct (STUN) between PC and phone. If the carrier blocks P2P, the
# viewer automatically drops to the JPEG relay stream carried inside the tunnel.

param(
    [int]$Port = 8443
)

$ErrorActionPreference = "Stop"
$root   = $PSScriptRoot
$server = Join-Path $root "server"
$binDir = Join-Path $server "bin"
$exe    = Join-Path $binDir "cloudflared.exe"

if (-not (Test-Path $exe)) {
    New-Item -ItemType Directory -Force -Path $binDir | Out-Null
    Write-Host "  downloading cloudflared..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe" `
        -OutFile $exe -UseBasicParsing
}
if (-not (Test-Path $exe)) { throw "cloudflared download failed" }

$key = if (Test-Path (Join-Path $server "key.txt")) {
    (Get-Content (Join-Path $server "key.txt") -Raw).Trim()
} else { "" }

$errLog = Join-Path $env:TEMP "remotedesk_tunnel.err.log"
Remove-Item $errLog -ErrorAction SilentlyContinue

$proc = Start-Process -FilePath $exe `
    -ArgumentList "tunnel", "--url", "http://127.0.0.1:$Port", "--no-autoupdate" `
    -RedirectStandardError $errLog -NoNewWindow -PassThru

Write-Host "  opening quick tunnel to http://127.0.0.1:$Port ..." -ForegroundColor Cyan

$url = $null
$deadline = (Get-Date).AddSeconds(35)
while ((Get-Date) -lt $deadline -and -not $proc.HasExited) {
    Start-Sleep -Milliseconds 400
    if (Test-Path $errLog) {
        $m = Select-String -Path $errLog -Pattern "https://[a-z0-9-]+\.trycloudflare\.com" -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($m) { $url = $m.Matches[0].Value; break }
    }
}

if (-not $url) {
    try { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force } } catch { }
    Write-Host "  tunnel did not come up. cloudflared output:" -ForegroundColor Yellow
    if (Test-Path $errLog) { Get-Content $errLog -Tail 15 }
    exit 1
}

Write-Host ""
Write-Host "  RemoteDesk tunnel is live" -ForegroundColor Green
Write-Host "  phone url : $url/" -ForegroundColor Green
Write-Host "  key       : $key (already baked into the page)" -ForegroundColor White
Write-Host "  (keep this window open; Ctrl+C to close)" -ForegroundColor DarkGray
Write-Host ""

try {
    $proc.WaitForExit()
} finally {
    try { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force } } catch { }
}
