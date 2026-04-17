const API_BASE = "http://127.0.0.1:8787";

async function postNav(payload) {
  try {
    await fetch(`${API_BASE}/api/nav/ingest`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify(payload),
    });
  } catch {
    // MVP: ignore (offline / backend not running)
  }
}

function sleep(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

function dbgSend(tabId, method, params = {}) {
  return new Promise((resolve, reject) => {
    chrome.debugger.sendCommand({ tabId }, method, params, (res) => {
      const err = chrome.runtime.lastError;
      if (err) reject(new Error(err.message));
      else resolve(res);
    });
  });
}

function dbgAttach(tabId) {
  return new Promise((resolve, reject) => {
    chrome.debugger.attach({ tabId }, "1.3", () => {
      const err = chrome.runtime.lastError;
      if (err) reject(new Error(err.message));
      else resolve();
    });
  });
}

function dbgDetach(tabId) {
  return new Promise((resolve) => {
    chrome.debugger.detach({ tabId }, () => resolve());
  });
}

async function runEcoIndexStrict(tab) {
  // Reproduit au mieux la méthodo décrite sur ecoindex.fr (sans headless):
  // - disable cache
  // - reload
  // - attendre 3s
  // - scroll bas
  // - attendre 3s
  // - compter Network.loadingFinished + sum encodedDataLength
  const tabId = tab.id;
  if (!tabId) return;

  let reqCount = 0;
  let sizeBytes = 0;
  const onEvent = (source, method, params) => {
    if (!source || source.tabId !== tabId) return;
    if (method === "Network.loadingFinished") {
      reqCount += 1;
      sizeBytes += Number(params?.encodedDataLength || 0);
    }
  };

  chrome.debugger.onEvent.addListener(onEvent);

  try {
    await dbgAttach(tabId);
    await dbgSend(tabId, "Network.enable");
    await dbgSend(tabId, "Page.enable");
    await dbgSend(tabId, "Runtime.enable");
    await dbgSend(tabId, "Network.setCacheDisabled", { cacheDisabled: true });

    // Reset counters just before reload
    reqCount = 0;
    sizeBytes = 0;

    await dbgSend(tabId, "Page.reload", { ignoreCache: true });
    await sleep(3000);
    await dbgSend(tabId, "Runtime.evaluate", { expression: "window.scrollTo(0, document.body.scrollHeight);", returnByValue: false });
    await sleep(3000);

    const domEval = await dbgSend(tabId, "Runtime.evaluate", {
      expression: "(function(){const total=document.getElementsByTagName('*').length;const svg=document.querySelectorAll('svg *').length;return Math.max(0,total-svg);})()",
      returnByValue: true,
    });
    const dom = Number(domEval?.result?.value || 0);
    const sizeKo = sizeBytes / 1024.0;

    const payload = {
      ts: Math.floor(Date.now() / 1000),
      tabId,
      url: tab.url || "",
      title: tab.title || "",
      domain: (() => { try { return new URL(tab.url || "").hostname; } catch { return ""; } })(),
      reason: "ecoindex-strict",
      bytes: sizeBytes,
      durationMs: 6000,
      dom,
      req: reqCount,
      sizeKo,
    };
    await postNav(payload);
  } finally {
    chrome.debugger.onEvent.removeListener(onEvent);
    await dbgDetach(tabId);
  }
}

chrome.runtime.onMessage.addListener((msg, sender) => {
  if (!msg || msg.type !== "CARBON_NAV") return;

  const tabId = sender?.tab?.id ?? null;
  const url = sender?.tab?.url ?? msg.url ?? "";
  const title = sender?.tab?.title ?? msg.title ?? "";

  const payload = {
    ts: Math.floor(Date.now() / 1000),
    tabId,
    url,
    title,
    domain: msg.domain || "",
    reason: msg.reason || "",
    bytes: msg.bytes || 0,
    durationMs: msg.durationMs || 0,
    dom: msg.dom || 0,
    req: msg.req || 0,
    sizeKo: msg.sizeKo || 0,
  };

  postNav(payload);
});

chrome.action.onClicked.addListener(async (tab) => {
  try {
    // Lance une mesure EcoIndex "strict" sur l’onglet actif.
    await runEcoIndexStrict(tab);
  } catch {
    // ignore (permissions / tab not ready)
  }
});

