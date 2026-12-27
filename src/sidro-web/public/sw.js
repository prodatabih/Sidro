const CACHE_NAME = 'sidro-pwa-v3.5';
const SHELL_URLS = ['/', '/index.html', '/manifest.webmanifest', '/icon-192.png', '/icon-512.png'];
const SHARE_DB_NAME = 'SidroShareQueueV1';
const SHARE_STORE_NAME = 'shares';

function openShareDb() {
  return new Promise((resolve, reject) => {
    const req = indexedDB.open(SHARE_DB_NAME, 1);
    req.onupgradeneeded = () => {
      const db = req.result;
      if (!db.objectStoreNames.contains(SHARE_STORE_NAME)) {
        db.createObjectStore(SHARE_STORE_NAME, { keyPath: 'id' });
      }
    };
    req.onsuccess = () => resolve(req.result);
    req.onerror = () => reject(req.error);
  });
}

async function savePendingShare(record) {
  const db = await openShareDb();
  return new Promise((resolve, reject) => {
    const tx = db.transaction(SHARE_STORE_NAME, 'readwrite');
    tx.objectStore(SHARE_STORE_NAME).put(record);
    tx.oncomplete = () => {
      db.close();
      resolve();
    };
    tx.onerror = () => {
      db.close();
      reject(tx.error);
    };
  });
}

self.addEventListener('install', (event) => {
  event.waitUntil(
    caches.open(CACHE_NAME).then((cache) => cache.addAll(SHELL_URLS)).then(() => self.skipWaiting())
  );
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches
      .keys()
      .then((keys) => Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;
  if (url.hostname.toLowerCase().startsWith('sef.')) return;

  // Android Web Share Target (POST /share-target with multipart/form-data)
  if (req.method === 'POST' && url.pathname === '/share-target') {
    event.respondWith(
      (async () => {
        try {
          const formData = await req.formData();
          const title = String(formData.get('title') || '').trim();
          const text = String(formData.get('text') || '').trim();
          const sharedUrl = String(formData.get('url') || '').trim();
          const rawFiles = formData.getAll('files');
          const files = [];
          for (const f of rawFiles) {
            if (f && typeof f === 'object' && 'size' in f && f.size > 0) {
              files.push({
                name: f.name || 'prilog.pdf',
                type: f.type || 'application/octet-stream',
                blob: f,
              });
            }
          }

          const id =
            (self.crypto && typeof self.crypto.randomUUID === 'function'
              ? self.crypto.randomUUID()
              : String(Date.now()) + '-' + Math.random().toString(36).slice(2));

          await savePendingShare({
            id,
            title,
            text,
            url: sharedUrl,
            files,
            createdAt: new Date().toISOString(),
          });

          return Response.redirect('/?share=' + encodeURIComponent(id), 303);
        } catch {
          return Response.redirect('/?share_error=1', 303);
        }
      })()
    );
    return;
  }

  // Fallback for GET /share-target?title=...&text=...&url=...
  if (req.method === 'GET' && url.pathname === '/share-target') {
    const target = new URL('/', self.location.origin);
    for (const k of ['title', 'text', 'url']) {
      const v = url.searchParams.get(k);
      if (v) target.searchParams.set('share_' + k, v);
    }
    event.respondWith(Response.redirect(target.toString(), 303));
    return;
  }

  if (req.method !== 'GET') return;

  // Never cache API or MCP calls in Service Worker (Dexie IndexedDB handles offline data cleanly)
  if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/mcp')) {
    return;
  }

  // Navigation requests: network-first, fallback to cached index.html for offline launch
  if (req.mode === 'navigate') {
    event.respondWith(
      fetch(req)
        .then((res) => {
          const copy = res.clone();
          caches.open(CACHE_NAME).then((cache) => cache.put('/index.html', copy)).catch(() => {});
          return res;
        })
        .catch(() => caches.match('/index.html'))
    );
    return;
  }

  // Static assets: cache-first with background refresh
  event.respondWith(
    caches.match(req).then((cached) => {
      const fetchPromise = fetch(req)
        .then((res) => {
          if (res && res.status === 200) {
            const copy = res.clone();
            caches.open(CACHE_NAME).then((cache) => cache.put(req, copy)).catch(() => {});
          }
          return res;
        })
        .catch(() => cached);
      return cached || fetchPromise;
    })
  );
});
