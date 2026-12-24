const CACHE = "sanatan-shell-v2";
const SHELL = ["/", "/index.html", "/manifest.json", "/manifest.webmanifest", "/icon.svg"];
const CACHEABLE_EXTERNAL = [
  "https://cdn.tailwindcss.com",
  "https://fonts.googleapis.com/css2?family=Inter:wght@400;500;600;700&family=Noto+Sans+Devanagari:wght@400;500;600;700&family=Playfair+Display:ital,wght@0,500;0,600;0,700;1,500&family=Yatra+One&display=swap"
];

self.addEventListener("install", event => {
  event.waitUntil(caches.open(CACHE).then(cache => cache.addAll(SHELL)));
  self.skipWaiting();
});

self.addEventListener("activate", event => {
  event.waitUntil(
    caches.keys().then(keys =>
      Promise.all(keys.filter(key => key !== CACHE).map(key => caches.delete(key)))
    )
  );
  self.clients.claim();
});

self.addEventListener("fetch", event => {
  if (event.request.method !== "GET") return;

  const url = new URL(event.request.url);
  if (url.origin === self.location.origin &&
      (url.pathname.startsWith("/api/") ||
       url.pathname.startsWith("/hubs/") ||
       url.pathname === "/health")) {
    return;
  }

  event.respondWith(
    fetch(event.request)
      .then(response => {
        const cacheable = url.origin === self.location.origin ||
          CACHEABLE_EXTERNAL.includes(event.request.url);
        if (response.ok && cacheable) {
          const copy = response.clone();
          caches.open(CACHE).then(cache => cache.put(event.request, copy));
        }
        return response;
      })
      .catch(() => caches.match(event.request).then(cached => cached || caches.match("/index.html")))
  );
});
