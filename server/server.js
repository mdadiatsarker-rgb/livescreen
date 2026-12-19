// language: JavaScript, file: server.js, runtime: Node 24
// RemoteDesk relay: pairs one PC agent with any number of phone viewers by shared key.
//   agent  -> binary frames  ->  all viewers
//   viewer -> JSON commands   ->  agent
// Also serves the mobile web app from ../mobile.
//
// env: PORT (8443) | RD_KEY (else key.txt next to this file) | TLS_CERT | TLS_KEY

'use strict';

const http = require('http');
const https = require('https');
const fs = require('fs');
const path = require('path');
const os = require('os');
const crypto = require('crypto');
const { WebSocketServer } = require('ws');

const ROOT = __dirname;
const MOBILE_DIR = path.resolve(ROOT, '..', 'mobile');
const PORT = parseInt(process.env.PORT || '8443', 10);

// ---------------------------------------------------------------- key

function loadKey() {
  if (process.env.RD_KEY) return process.env.RD_KEY.trim();
  const file = path.join(ROOT, 'key.txt');
  try {
    const existing = fs.readFileSync(file, 'utf8').trim();
    if (existing) return existing;
  } catch { /* first run */ }
  const fresh = crypto.randomBytes(9).toString('base64url');
  fs.writeFileSync(file, fresh + '\n');
  return fresh;
}

const KEY = loadKey();

function safeEqual(a, b) {
  const ba = Buffer.from(String(a));
  const bb = Buffer.from(String(b));
  if (ba.length !== bb.length) return false;
  return crypto.timingSafeEqual(ba, bb);
}

// ---------------------------------------------------------------- static

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.png': 'image/png',
  '.svg': 'image/svg+xml',
  '.ico': 'image/x-icon',
  '.webmanifest': 'application/manifest+json',
  '.json': 'application/json; charset=utf-8'
};

function serveStatic(req, res) {
  let rel = decodeURIComponent((req.url || '/').split('?')[0]);
  if (rel === '/' || rel === '') rel = '/index.html';

  const target = path.resolve(MOBILE_DIR, '.' + rel);
  if (!target.startsWith(MOBILE_DIR)) { res.writeHead(403).end('forbidden'); return; }

  // the web app gets the access key injected server-side, so plain https://host/ works
  if (rel === '/index.html') {
    fs.readFile(target, 'utf8', (err, html) => {
      if (err) { res.writeHead(404).end('not found'); return; }
      res.writeHead(200, {
        'content-type': MIME['.html'],
        'cache-control': 'no-store',
        'x-content-type-options': 'nosniff'
      });
      res.end(html.replace('"__RD_KEY__"', JSON.stringify(KEY)));
    });
    return;
  }

  fs.stat(target, (err, st) => {
    if (err || !st.isFile()) { res.writeHead(404).end('not found'); return; }
    const type = MIME[path.extname(target).toLowerCase()] || 'application/octet-stream';
    res.writeHead(200, {
      'content-type': type,
      'cache-control': 'no-store',
      'x-content-type-options': 'nosniff'
    });
    fs.createReadStream(target).pipe(res);
  });
}

// ---------------------------------------------------------------- rooms

/** key -> { host: WebSocket|null, viewers: Set<WebSocket> } */
const rooms = new Map();
let nextViewerId = 1;

function room(key) {
  let r = rooms.get(key);
  if (!r) { r = { host: null, viewers: new Set() }; rooms.set(key, r); }
  return r;
}

function notifyHost(r) {
  if (r.host && r.host.readyState === 1) {
    try { r.host.send(JSON.stringify({ t: 'viewer', n: r.viewers.size })); } catch { }
  }
}

function notifyHostJoin(r, vid) {
  if (r.host && r.host.readyState === 1) {
    try { r.host.send(JSON.stringify({ t: 'viewer', n: r.viewers.size, id: vid })); } catch { }
  }
}

function notifyHostGone(r, vid) {
  if (r.host && r.host.readyState === 1) {
    try { r.host.send(JSON.stringify({ t: 'viewer-gone', id: vid, n: r.viewers.size })); } catch { }
  }
}

function dropRoomIfEmpty(key, r) {
  if (!r.host && r.viewers.size === 0) rooms.delete(key);
}

// ---------------------------------------------------------------- http

let server;
if (process.env.TLS_CERT && process.env.TLS_KEY) {
  server = https.createServer({
    cert: fs.readFileSync(process.env.TLS_CERT),
    key: fs.readFileSync(process.env.TLS_KEY)
  }, handler);
} else {
  server = http.createServer(handler);
}

function handler(req, res) {
  if (req.url === '/health') {
    res.writeHead(200, { 'content-type': 'application/json' });
    res.end(JSON.stringify({
      ok: true,
      rooms: rooms.size,
      hosts: [...rooms.values()].filter(r => r.host).length,
      viewers: [...rooms.values()].reduce((n, r) => n + r.viewers.size, 0)
    }));
    return;
  }
  serveStatic(req, res);
}

// ---------------------------------------------------------------- ws

const wss = new WebSocketServer({ server, path: '/ws', maxPayload: 8 * 1024 * 1024 });

wss.on('connection', (ws, req) => {
  const url = new URL(req.url, 'http://localhost');
  const role = url.searchParams.get('role');
  const key = url.searchParams.get('key') || '';
  const ip = (req.socket.remoteAddress || '').replace('::ffff:', '');

  if (!KEY || !safeEqual(key, KEY)) {
    ws.close(4003, 'bad key');
    return;
  }
  if (role !== 'host' && role !== 'viewer') {
    ws.close(4004, 'bad role');
    return;
  }

  const r = room(key);
  ws.isAlive = true;
  ws.on('pong', () => { ws.isAlive = true; });

  if (role === 'host') {
    if (r.host && r.host.readyState === 1) {
      try { r.host.close(4001, 'replaced by new host'); } catch { }
    }
    r.host = ws;
    log(`host connected from ${ip}`);

    ws.on('message', (data, isBinary) => {
      if (isBinary) {
        for (const v of r.viewers) {
          if (v.readyState === 1) {
            try { v.send(data, { binary: true }); } catch { }
          }
        }
        return;
      }
      // host -> viewer(s): {"to": <viewerId>} targets one, otherwise broadcast
      const text = data.toString();
      // app-level heartbeat: agent sends {"t":"ping"} and expects {"t":"pong"} to detect dead links
      if (text === '{"t":"ping"}') {
        try { ws.send('{"t":"pong"}'); } catch { }
        return;
      }
      let target = null;
      try {
        const m = JSON.parse(text);
        if (m && typeof m.to === 'number') target = m.to;
      } catch { }
      for (const v of r.viewers) {
        if (v.readyState !== 1) continue;
        if (target !== null && v.vid !== target) continue;
        try { v.send(text); } catch { }
      }
    });

    ws.on('close', () => {
      if (r.host === ws) r.host = null;
      log(`host disconnected (${ip})`);
      for (const v of r.viewers) {
        if (v.readyState === 1) {
          try { v.send(JSON.stringify({ t: 'host-down' })); } catch { }
        }
      }
      dropRoomIfEmpty(key, r);
    });

    notifyHost(r);
    // viewers already waiting (phone stayed open while the PC agent reconnected)
    for (const v of r.viewers) {
      if (v.vid) notifyHostJoin(r, v.vid);
    }
  } else {
    ws.vid = nextViewerId++;
    r.viewers.add(ws);
    log(`viewer #${ws.vid} connected from ${ip} (${r.viewers.size} total)`);

    ws.on('message', (data, isBinary) => {
      if (isBinary) return;
      const text = data.toString();
      if (text === '{"t":"ping"}') {
        try { ws.send('{"t":"pong"}'); } catch { }
        return;
      }
      if (r.host && r.host.readyState === 1) {
        try { r.host.send(text); } catch { }
      }
    });

    ws.on('close', () => {
      r.viewers.delete(ws);
      log(`viewer #${ws.vid} disconnected (${ip})`);
      notifyHostGone(r, ws.vid);
      dropRoomIfEmpty(key, r);
    });

    try { ws.send(JSON.stringify({ t: 'welcome', id: ws.vid })); } catch { }
    if (r.host && r.host.readyState === 1) {
      try { ws.send(JSON.stringify({ t: 'host-up' })); } catch { }
    }
    notifyHostJoin(r, ws.vid);
  }

  ws.on('error', () => { });
});

// heartbeat: drop half-open sockets so a phone that lost signal frees the slot
const heartbeat = setInterval(() => {
  for (const ws of wss.clients) {
    if (ws.isAlive === false) { ws.terminate(); continue; }
    ws.isAlive = false;
    try { ws.ping(); } catch { }
  }
}, 25000);
wss.on('close', () => clearInterval(heartbeat));

// ---------------------------------------------------------------- boot

function log(msg) {
  console.log(`[${new Date().toISOString().slice(11, 19)}] ${msg}`);
}

function lanAddresses() {
  const out = [];
  for (const [name, addrs] of Object.entries(os.networkInterfaces())) {
    for (const a of addrs || []) {
      if (a.family === 'IPv4' && !a.internal) out.push({ name, address: a.address });
    }
  }
  return out;
}

server.listen(PORT, '0.0.0.0', () => {
  const scheme = process.env.TLS_CERT ? 'https' : 'http';
  console.log('');
  console.log('  RemoteDesk relay up');
  console.log('  ------------------');
  console.log(`  key       : ${KEY}`);
  console.log(`  port      : ${PORT}`);
  console.log(`  mobile    : ${MOBILE_DIR}`);
  console.log(`  local     : ${scheme}://127.0.0.1:${PORT}/`);
  for (const { name, address } of lanAddresses()) {
    console.log(`  lan       : ${scheme}://${address}:${PORT}/   (${name})`);
  }
  console.log('');
  console.log('  Open one of the lan urls on the phone. Agent config.json must point at');
  console.log(`  ws://<this-host>:${PORT}/ws with key ${KEY}`);
  console.log('');
});

server.on('error', (err) => {
  console.error(`relay listen failed on port ${PORT}: ${err.code || ''} ${err.message}`);
  process.exit(1);
});

process.on('uncaughtException', (err) => {
  console.error('relay uncaught exception:', err);
  process.exit(1);
});

process.on('SIGINT', () => { console.log('\nshutting down'); server.close(); process.exit(0); });
