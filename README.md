# RemoteDesk

Remote desktop from the phone: a silent Windows agent streams the PC screen and accepts
mouse/keyboard control; a Node relay pairs the PC with the phone browser; a mobile web
app is the viewer/controller. Video uses **WebRTC (VP8 / libvpx)** with **JPEG over the
relay WebSocket** as automatic fallback.

```
phone browser  <-- ws (signaling + input) -->  relay (node, :8443)  <-- ws -->  PC agent
     ^                                                                              |
     +============ WebRTC VP8 media (P2P, STUN) ====================================+
     +--- JPEG fallback frames over the relay WebSocket when WebRTC cannot connect -+
```

## Layout

| Path | What |
|---|---|
| `agent/` | C# .NET 9 WinExe. Capture via raw `BitBlt` + GDI+, input via `SendInput`, VP8 encode via SIPSorcery + libvpx (`vpxmd.dll` embedded in the exe, unpacked once to `%LOCALAPPDATA%\RemoteDesk\native`). |
| `dist/RemoteDeskAgent.exe` | published single-file self-contained agent (~57 MB); `dist/config.json` holds server/key/fps/quality/maxWidth/monitor |
| `server/server.js` | relay: static mobile app, WS rooms by key, host binary→viewers, host text targeted by `to`, viewer text→host, heartbeats |
| `mobile/index.html` | phone viewer: WebRTC `<video>` + JPEG canvas fallback, touch mouse/trackpad, scroll, keys, text, quality/fps sliders, wake lock |
| `install.ps1` | writes config/key, registers HKCU Run autostart for agent + hidden relay launcher, opens firewall port, starts both, prints phone URL |
| `tunnel.ps1` | Cloudflare quick tunnel for WAN access from outside the LAN |
| `server/key.txt` | active access key (also in `dist/config.json` and the printed phone URL) |

## Install / update (Windows)

```powershell
cd C:\Users\ADIAT\Desktop\hell\remotedesk
.\install.ps1                          # run as admin for the firewall rule
.\install.ps1 -Key <existing-key>     # keep the current key (phones remember it)
.\install.ps1 -Uninstall               # remove Run keys + stop processes
```

Requirements: .NET 9 SDK (only to rebuild the agent), Node.js + `npm install` in `server/`.

## Phone

- Same Wi-Fi: `http://<pc-lan-ip>:8443/` (installer prints it). No key in the URL — the relay
  injects the key into the page server-side. `?key=<key>` still works and is stripped from the
  address bar after boot.
- Remote: run `.\tunnel.ps1`, open the printed `https://...trycloudflare.com/`.
- Start / Stop in the HUD (or the centered Start overlay) opens and closes the session.
- The floating `R CLICK` tab on the right edge right-clicks wherever the cursor currently points
  (long-press on the screen does the same).
- **Install as app**: every visit in a phone browser shows the Install banner (closing it only
  hides it for that page load; the installed standalone app does not show it). Android Chrome
  uses the native install prompt; iOS/other browsers show Add-to-Home-Screen steps. The PWA
  (`manifest.webmanifest`, `sw.js`, `icons/`) runs fullscreen with no browser chrome.
- **Fullscreen**: `⛶ Full` hides every control so only the PC screen is visible; the small `✕`
  in the top-right corner leaves it. Zoom works in fullscreen too.
- **Zoom**: pinch with two fingers (zooms around the pinch point), or expand `▴ Controls` and
  use `−` / `1×` / `+` (1×–5×). Two-finger drag pans the zoomed view; at 1× two-finger drag
  scrolls the PC. Mouse/touch input maps correctly through the zoom and pan.
- **Scroll / drag**: one finger moves the mouse, tap = left click, double-tap = double click
  (both clicks land on the same PC point), long-press = right click, drag = left-button drag;
  two-finger drag scrolls the PC at 1×. The bottom handle `▴ Controls` opens keys,
  `D-click`/`R-click`/`M-click` (at the last cursor point), zoom, fullscreen, quality and FPS
  sliders.

Status line shows `live · rtc` when WebRTC is flowing, `live · relay` when on the JPEG
fallback. Input always goes over the relay WebSocket regardless of video path.

## Config (`dist/config.json`)

```json
{
  "server": "ws://127.0.0.1:8443/ws",
  "key": "<generated-by-install.ps1>",
  "fps": 30,
  "quality": 55,
  "maxWidth": 1280,
  "monitor": -1
}
```

`quality` (20–95) drives JPEG quality and the VP8 target bitrate (~350–3600 kbps scaled
by resolution and fps). `monitor: -1` captures the whole virtual desktop. Stream is fixed at
30 fps (1280-wide cap, 1280x720 on a 1920x1080 screen); the FPS slider is locked to 30.
Capture runs on its own paced thread with StretchBlt into a scaled bitmap, overlapping the
VP8 encode (cpu-used 8, 4 libvpx threads, CBR) on the session loop; fallback JPEG is encoded
from the same BGR frame.

## WebRTC signaling protocol (over the relay WS, JSON text)

| Dir | Message |
|---|---|
| relay→viewer | `{t:"welcome", id}` then `{t:"host-up"}` if the PC agent is connected |
| relay→host | `{t:"viewer", n, id}` per join, `{t:"viewer-gone", id, n}` on leave |
| host→viewer | `{t:"sdp", to, sdp}` (offer, ICE gathered), `{t:"webrtc-unavailable", to}`, `{t:"res", w, h}` |
| viewer→host | `{t:"answer", from, sdp}`, `{t:"cand", from, c, mid, idx}`, `{t:"fallback", from}` |
| both | viewer input: `m`, `b`, `w`, `k`, `txt`, `q`, `fps`, `mon` |

Video track: VP8, payload type 96, 90 kHz clock, SendOnly from the agent. ICE servers:
`stun:stun.l.google.com:19302`. If the offer/answer or ICE fails, or libvpx cannot load
on the PC, the viewer receives `webrtc-unavailable` (or times out in 7 s) and the agent
switches that viewer to JPEG frames on the relay socket. A viewer reporting
`fallback` is moved the same way.

Hosts: `127.0.0.1:8443` LAN only. For WAN beyond the quick tunnel, point `server` at a
public relay with `TLS_CERT`/`TLS_KEY` (or an `https://` reverse proxy with WS upgrade).

## Deploy the relay (Render)

The relay is also the phone web app, so hosting it gives a permanent `https://...` URL.

Render "New Web Service" values:

| Field | Value |
|---|---|
| Root Directory | `server` |
| Build Command | `yarn` |
| Start Command | `yarn start` |
| Env var | `RD_KEY` = your current key (`server/key.txt` on the PC) |

`PORT` is read from the environment, so Render's port binding just works. Set `RD_KEY`
explicitly: without it the relay generates a fresh `key.txt` on every boot and the PC
agent stops matching. Then point the agent at the service:

```json
{ "server": "wss://<your-service>.onrender.com/ws", "key": "<RD_KEY>", "fps": 30, "quality": 55, "maxWidth": 1280, "monitor": -1 }
```

`render.yaml` in the repo root encodes the same settings (Blueprint deploy). On Render's
free plan the service sleeps when idle; WebRTC reconnects on the next Start.

## Logs

- Agent: `%APPDATA%\RemoteDesk\agent.log`
- Relay: console output of `node server.js` (hidden under `wscript.exe` from the Run key)
