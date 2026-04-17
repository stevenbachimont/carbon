function getDomain(url) {
  try {
    return new URL(url).hostname || "";
  } catch {
    return "";
  }
}

function sumTransferBytes() {
  // performance entries (Chrome) provide transferSize per resource
  let sum = 0;

  // Add main document when available
  const navEntries = performance.getEntriesByType("navigation") || [];
  for (const e of navEntries) {
    const v = Number(e.transferSize || 0);
    if (v > 0) sum += v;
  }

  const entries = performance.getEntriesByType("resource") || [];
  for (const e of entries) {
    // transferSize includes headers, 0 for cached resources
    const v = Number(e.transferSize || 0);
    if (v > 0) sum += v;
  }
  // navigation entry transferSize isn't exposed consistently; resource sum is still useful.
  return sum;
}

function getDomNodesExcludingSvgChildren() {
  const total = document.getElementsByTagName("*").length;
  const svgChildren = document.querySelectorAll("svg *").length;
  return Math.max(0, total - svgChildren);
}

function getRequestCountApprox() {
  // Approximation proche d'EcoIndex: nombre de requêtes "externes".
  // On compte les ressources observées par performance (hors data:).
  const resources = performance.getEntriesByType("resource") || [];
  let n = 0;
  for (const e of resources) {
    const name = String(e.name || "");
    if (!name || name.startsWith("data:")) continue;
    n++;
  }
  // +1 pour le document principal
  return n + 1;
}

let startMs = Date.now();
let lastSentUrl = location.href;
let lastSentBytes = 0;
let lastSentAtMs = startMs;

function sendSnapshot(reason) {
  const now = Date.now();
  const totalBytes = sumTransferBytes();
  const durationMs = Math.max(0, now - lastSentAtMs);
  const bytes = Math.max(0, totalBytes - lastSentBytes);

  lastSentBytes = totalBytes;
  lastSentAtMs = now;

  // Avoid spamming empty events
  if (bytes === 0 && durationMs < 1000) return;

  chrome.runtime.sendMessage({
    type: "CARBON_NAV",
    reason,
    url: location.href,
    title: document.title || "",
    domain: getDomain(location.href),
    bytes,
    durationMs,
    dom: getDomNodesExcludingSvgChildren(),
    req: getRequestCountApprox(),
    sizeKo: totalBytes / 1024.0,
  });
}

// Send after load settles
window.addEventListener("load", () => {
  setTimeout(() => sendSnapshot("load+2s"), 2000);
});

// When page is hidden or closed, send one last snapshot
document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "hidden") sendSnapshot("hidden");
});
window.addEventListener("pagehide", () => sendSnapshot("pagehide"));

// SPA navigation: detect URL change by polling (MVP)
setInterval(() => {
  if (location.href !== lastSentUrl) {
    sendSnapshot("spa-nav");
    lastSentUrl = location.href;
    startMs = Date.now();
    lastSentAtMs = startMs;
    lastSentBytes = 0;
  }
}, 1500);

