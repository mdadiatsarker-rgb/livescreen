// RemoteDesk service worker: makes the viewer installable as a PWA and keeps the shell available.
// Never caches "/" or "/index.html" — the relay injects the access key server-side on every load.
const CACHE = 'remotedesk-v1';
const ASSETS = [
  '/manifest.webmanifest',
  '/icons/icon-192.png',
  '/icons/icon-512.png',
  '/icons/icon-180.png'
];

self.addEventListener('install', (e) => {
  e.waitUntil(
    caches.open(CACHE)
      .then((c) => c.addAll(ASSETS))
      .then(() => self.skipWaiting())
  );
});

self.addEventListener('activate', (e) => {
  e.waitUntil(
    caches.keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== CACHE).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (e) => {
  const req = e.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== location.origin) return;
  if (url.pathname === '/ws' || url.pathname === '/health') return;
  if (url.pathname === '/' || url.pathname === '/index.html') return; // per-request key injection

  e.respondWith(
    fetch(req)
      .then((res) => {
        if (res && res.ok && ASSETS.indexOf(url.pathname) !== -1) {
          const copy = res.clone();
          caches.open(CACHE).then((c) => c.put(url.pathname, copy));
        }
        return res;
      })
      .catch(() => caches.match(url.pathname))
  );
});
