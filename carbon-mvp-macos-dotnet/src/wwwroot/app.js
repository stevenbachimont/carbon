const $ = (id) => document.getElementById(id);

const hiddenApps = new Set();
let highlightApp = null;
let lastTotalPoints = [];
let lastSeries = [];
const hiddenNavDomains = new Set();
let highlightNavDomain = null;
let lastNavPoints = [];

function setOnline(ok, msg) {
  $("dot").classList.toggle("ok", ok);
  $("status").textContent = msg;
}

function fmt(n, digits = 2) {
  if (n === null || n === undefined || Number.isNaN(n)) return "—";
  return Number(n).toFixed(digits);
}

function safeNum(x, fallback = 0) {
  const n = Number(x);
  return Number.isFinite(n) ? n : fallback;
}

function colorForApp(app) {
  const s = String(app || "unknown");
  let h = 0;
  for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) >>> 0;
  const hue = h % 360;
  return { fill: `hsla(${hue}, 85%, 60%, 0.18)`, stroke: `hsla(${hue}, 85%, 65%, 0.95)` };
}

function renderChips(series) {
  const root = $("chips");
  if (!root) return;

  root.replaceChildren();
  const items = (series || []).map(s => s.app || "unknown");
  if (!items.length) {
    const msg = document.createElement("div");
    msg.className = "small";
    msg.textContent = "Aucune app à afficher pour l’instant (attends 5–10s).";
    root.appendChild(msg);
    return;
  }

  for (const name of items) {
    const col = colorForApp(name);
    const chip = document.createElement("div");
    chip.className = "chip";
    chip.dataset.app = name;
    if (hiddenApps.has(name)) chip.classList.add("off");
    if (highlightApp && highlightApp === name) chip.classList.add("active");

    const sw = document.createElement("span");
    sw.className = "swatch";
    sw.style.background = col.stroke;

    const txt = document.createElement("span");
    txt.className = "name mono";
    txt.title = name;
    txt.textContent = name;

    chip.appendChild(sw);
    chip.appendChild(txt);

    chip.addEventListener("mouseenter", () => { highlightApp = name; redraw(); });
    chip.addEventListener("mouseleave", () => { highlightApp = null; redraw(); });
    chip.addEventListener("click", () => {
      if (hiddenApps.has(name)) hiddenApps.delete(name);
      else hiddenApps.add(name);
      redraw();
    });

    root.appendChild(chip);
  }
}

function renderTopApps(apps) {
  const root = $("apps");
  if (!root) return;

  if (!apps || !apps.length) {
    root.textContent = "—";
    return;
  }

  root.replaceChildren();
  for (const x of apps.slice(0, 10)) {
    const name = x.app || "unknown";
    const col = colorForApp(name);
    const wh = Number(x.wh || 0);
    const kwh = wh / 1000;
    const co2g = Number(x.co2g || 0);

    const row = document.createElement("div");
    row.className = "app-row";
    row.dataset.app = name;
    if (hiddenApps.has(name)) row.style.opacity = "0.45";
    if (highlightApp && highlightApp === name) row.classList.add("active");

    const dot = document.createElement("span");
    dot.className = "app-dot";
    dot.style.background = col.stroke;

    const n = document.createElement("div");
    n.className = "app-name mono";
    n.title = name;
    n.textContent = name;

    const m = document.createElement("div");
    m.className = "app-metrics mono small";
    m.textContent = `${kwh.toFixed(4)} kWh · ${co2g.toFixed(2)} gCO₂`;

    row.appendChild(dot);
    row.appendChild(n);
    row.appendChild(m);
    row.addEventListener("mouseenter", () => { highlightApp = name; redraw(); });
    row.addEventListener("mouseleave", () => { highlightApp = null; redraw(); });
    row.addEventListener("click", () => {
      if (hiddenApps.has(name)) hiddenApps.delete(name);
      else hiddenApps.add(name);
      redraw();
    });
    root.appendChild(row);
  }
}

function renderNetApps(apps) {
  const root = $("netApps");
  if (!root) return;
  if (!apps || !apps.length) {
    root.textContent = "—";
    return;
  }
  root.replaceChildren();
  for (const x of apps.slice(0, 10)) {
    const name = x.app || "unknown";
    const col = colorForApp(name);
    const totalMb = Number(x.totalMb || 0);
    const inMb = Number(x.inMb || 0);
    const outMb = Number(x.outMb || 0);

    const row = document.createElement("div");
    row.className = "app-row";

    const dot = document.createElement("span");
    dot.className = "app-dot";
    dot.style.background = col.stroke;

    const n = document.createElement("div");
    n.className = "app-name mono";
    n.title = name;
    n.textContent = name;

    const m = document.createElement("div");
    m.className = "app-metrics mono small";
    m.textContent = `${totalMb.toFixed(1)} MB (↓${inMb.toFixed(1)} / ↑${outMb.toFixed(1)})`;

    row.appendChild(dot);
    row.appendChild(n);
    row.appendChild(m);
    root.appendChild(row);
  }
}

function drawWattsTotalAndApps(totalPoints, series) {
  const showTotal = $("showTotal") ? $("showTotal").checked : true;

  const c = $("chart");
  const ctx = c.getContext("2d");
  const w = c.width, h = c.height;
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue("--card").trim() || "rgba(255,255,255,.06)";
  ctx.fillRect(0, 0, w, h);
  if (!totalPoints || totalPoints.length < 2) return;

  const xs = totalPoints.map(p => p.ts);
  const ysTotal = totalPoints.map(p => p.watts);
  const ysApps = (series || []).flatMap(s => (s.points || []).map(p => p.watts || 0));
  const ys = (showTotal ? ysTotal : []).concat(ysApps);
  const minY = Math.min(...ys);
  const maxY = Math.max(...ys);
  const padY = (maxY - minY) * 0.15 + 1;
  const y0 = minY - padY;
  const y1 = maxY + padY;

  const minX = xs[0], maxX = xs[xs.length - 1];
  const xScale = (t) => (maxX === minX) ? 12 : ((t - minX) / (maxX - minX)) * (w - 24) + 12;
  const yScale = (v) => (y1 === y0) ? h/2 : h - (((v - y0) / (y1 - y0)) * (h - 24) + 12);

  ctx.strokeStyle = "rgba(255,255,255,.10)";
  for (let i = 0; i <= 4; i++) {
    const yy = 12 + (i * (h - 24)) / 4;
    ctx.beginPath(); ctx.moveTo(12, yy); ctx.lineTo(w - 12, yy); ctx.stroke();
  }

  // Courbes par app (comparatif)
  ctx.lineCap = "round";
  ctx.lineJoin = "round";
  for (const s of (series || [])) {
    const pts = s.points || [];
    if (pts.length < 2) continue;
    const name = s.app || "unknown";
    if (hiddenApps.has(name)) continue;
    const col = colorForApp(name);
    const isHi = highlightApp && highlightApp === name;
    const isDim = highlightApp && highlightApp !== name;
    ctx.strokeStyle = col.stroke;
    ctx.globalAlpha = isDim ? 0.18 : 0.95;
    ctx.lineWidth = isHi ? 2.8 : 1.7;
    ctx.beginPath();
    ctx.moveTo(xScale(pts[0].ts), yScale(pts[0].watts || 0));
    for (let i = 1; i < pts.length; i++) ctx.lineTo(xScale(pts[i].ts), yScale(pts[i].watts || 0));
    ctx.stroke();
  }
  ctx.globalAlpha = 1;

  // Courbe total (au-dessus)
  if (showTotal) {
    ctx.strokeStyle = getComputedStyle(document.documentElement).getPropertyValue("--accent").trim() || "#7aa2ff";
    ctx.globalAlpha = highlightApp ? 0.35 : 0.95;
    ctx.lineWidth = 2.6;
    ctx.beginPath();
    ctx.moveTo(xScale(xs[0]), yScale(ysTotal[0]));
    for (let i = 1; i < totalPoints.length; i++) ctx.lineTo(xScale(xs[i]), yScale(ysTotal[i]));
    ctx.stroke();
    ctx.globalAlpha = 1;
  }
}

function redraw() {
  renderChips(lastSeries);
  drawWattsTotalAndApps(lastTotalPoints, lastSeries);
}

function drawPct(points) {
  const c = $("chartPct");
  const ctx = c.getContext("2d");
  const w = c.width, h = c.height;
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue("--card").trim() || "rgba(255,255,255,.06)";
  ctx.fillRect(0, 0, w, h);
  if (!points || points.length < 2) return;

  const xs = points.map(p => p.ts);
  const minX = xs[0], maxX = xs[xs.length - 1];
  const xScale = (t) => (maxX === minX) ? 12 : ((t - minX) / (maxX - minX)) * (w - 24) + 12;
  const yScale = (v) => h - ((v / 100) * (h - 24) + 12);

  ctx.strokeStyle = "rgba(255,255,255,.10)";
  for (let i = 0; i <= 4; i++) {
    const yy = 12 + (i * (h - 24)) / 4;
    ctx.beginPath(); ctx.moveTo(12, yy); ctx.lineTo(w - 12, yy); ctx.stroke();
  }

  const accent = getComputedStyle(document.documentElement).getPropertyValue("--accent").trim() || "#7aa2ff";
  const cpu = points.map(p => p.cpuSystemPct ?? 0);
  const ram = points.map(p => p.ramSystemPct ?? 0);

  function line(series, color) {
    ctx.strokeStyle = color; ctx.lineWidth = 2;
    ctx.beginPath();
    ctx.moveTo(xScale(xs[0]), yScale(series[0]));
    for (let i = 1; i < series.length; i++) ctx.lineTo(xScale(xs[i]), yScale(series[i]));
    ctx.stroke();
  }

  line(cpu, accent);
  line(ram, "rgba(57,217,138,.95)");
}

function drawNet(points) {
  const c = $("chartNet");
  if (!c) return;
  const ctx = c.getContext("2d");
  const w = c.width, h = c.height;
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue("--card").trim() || "rgba(255,255,255,.06)";
  ctx.fillRect(0, 0, w, h);
  if (!points || points.length < 2) return;

  const xs = points.map(p => p.ts);
  const minX = xs[0], maxX = xs[xs.length - 1];
  const xScale = (t) => (maxX === minX) ? 12 : ((t - minX) / (maxX - minX)) * (w - 24) + 12;

  const ins = points.map(p => Number(p.netInMbps || 0));
  const outs = points.map(p => Number(p.netOutMbps || 0));
  const ys = ins.concat(outs);
  const minY = 0;
  const maxY = Math.max(1, ...ys);
  const padY = maxY * 0.15 + 0.2;
  const y0 = Math.max(0, minY - padY);
  const y1 = maxY + padY;
  const yScale = (v) => (y1 === y0) ? h/2 : h - (((v - y0) / (y1 - y0)) * (h - 24) + 12);

  ctx.strokeStyle = "rgba(255,255,255,.10)";
  for (let i = 0; i <= 4; i++) {
    const yy = 12 + (i * (h - 24)) / 4;
    ctx.beginPath(); ctx.moveTo(12, yy); ctx.lineTo(w - 12, yy); ctx.stroke();
  }

  function line(series, color) {
    ctx.strokeStyle = color;
    ctx.lineWidth = 2;
    ctx.lineCap = "round";
    ctx.lineJoin = "round";
    ctx.beginPath();
    ctx.moveTo(xScale(xs[0]), yScale(series[0]));
    for (let i = 1; i < series.length; i++) ctx.lineTo(xScale(xs[i]), yScale(series[i]));
    ctx.stroke();
  }

  line(ins, "rgba(168, 85, 247, .95)");  // violet
  line(outs, "rgba(245, 158, 11, .95)"); // orange
}

function drawNav(points) {
  const c = $("chartNav");
  if (!c) return;
  const ctx = c.getContext("2d");
  const w = c.width, h = c.height;
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue("--card").trim() || "rgba(255,255,255,.06)";
  ctx.fillRect(0, 0, w, h);
  if (!points || points.length < 2) return;

  // On filtre les localhost : ils ne doivent pas apparaître dans la navigation.
  const filtered = points.filter(p => {
    const d = (p.domain || "").toLowerCase();
    return d && d !== "localhost" && d !== "127.0.0.1";
  });
  if (!filtered.length) return;

  const xs = filtered.map(p => p.ts);
  const ys = filtered.map(p => Number(p.ecoIndex || 0));
  const minX = xs[0], maxX = xs[xs.length - 1];
  const xScale = (t) => (maxX === minX) ? 12 : ((t - minX) / (maxX - minX)) * (w - 24) + 12;
  const maxY = Math.max(100, ...ys, 1e-6);
  const yScale = (v) => h - (((v) / (maxY)) * (h - 24) + 12);

  ctx.strokeStyle = "rgba(255,255,255,.10)";
  for (let i = 0; i <= 4; i++) {
    const yy = 12 + (i * (h - 24)) / 4;
    ctx.beginPath(); ctx.moveTo(12, yy); ctx.lineTo(w - 12, yy); ctx.stroke();
  }

  const byDomain = new Map();
  for (const p of filtered) {
    const domain = p.domain || "unknown";
    if (!byDomain.has(domain)) byDomain.set(domain, []);
    byDomain.get(domain).push(p);
  }

  ctx.lineCap = "round";
  ctx.lineJoin = "round";
  for (const [domain, pts] of byDomain.entries()) {
    if (hiddenNavDomains.has(domain) || pts.length < 1) continue;
    const col = colorForApp(domain);
    const isHi = highlightNavDomain && highlightNavDomain === domain;
    const isDim = highlightNavDomain && highlightNavDomain !== domain;
    ctx.strokeStyle = col.stroke;
    ctx.globalAlpha = isDim ? 0.18 : 0.95;
    ctx.lineWidth = isHi ? 2.8 : 1.8;
    ctx.beginPath();
    ctx.moveTo(xScale(pts[0].ts), yScale(Number(pts[0].ecoIndex || 0)));
    for (let i = 1; i < pts.length; i++) {
      ctx.lineTo(xScale(pts[i].ts), yScale(Number(pts[i].ecoIndex || 0)));
    }
    ctx.stroke();

    // Beaucoup de domaines n'ont qu'une seule mesure : on dessine toujours les points
    // pour rendre le graphe lisible même sans segment.
    ctx.fillStyle = col.stroke;
    ctx.globalAlpha = isDim ? 0.22 : 1;
    for (const p of pts) {
      const x = xScale(p.ts);
      const y = yScale(Number(p.ecoIndex || 0));
      ctx.beginPath();
      ctx.arc(x, y, isHi ? 4.2 : 3.2, 0, Math.PI * 2);
      ctx.fill();
    }
  }
  ctx.globalAlpha = 1;
}

function renderNavChips(points) {
  const root = $("navChips");
  if (!root) return;
  root.replaceChildren();

  const domains = [...new Set(
    (points || [])
      .map(p => p.domain || "unknown")
      .filter(d => {
        const x = String(d).toLowerCase();
        return x && x !== "localhost" && x !== "127.0.0.1";
      })
  )];
  if (!domains.length) {
    const msg = document.createElement("div");
    msg.className = "small";
    msg.textContent = "Aucun domaine mesure pour l’instant.";
    root.appendChild(msg);
    return;
  }

  for (const domain of domains) {
    const col = colorForApp(domain);
    const chip = document.createElement("div");
    chip.className = "chip";
    if (hiddenNavDomains.has(domain)) chip.classList.add("off");
    if (highlightNavDomain && highlightNavDomain === domain) chip.classList.add("active");

    const sw = document.createElement("span");
    sw.className = "swatch";
    sw.style.background = col.stroke;
    const txt = document.createElement("span");
    txt.className = "name mono";
    txt.title = domain;
    txt.textContent = domain;

    chip.appendChild(sw);
    chip.appendChild(txt);
    chip.addEventListener("mouseenter", () => { highlightNavDomain = domain; redrawNav(); });
    chip.addEventListener("mouseleave", () => { highlightNavDomain = null; redrawNav(); });
    chip.addEventListener("click", () => {
      if (hiddenNavDomains.has(domain)) hiddenNavDomains.delete(domain);
      else hiddenNavDomains.add(domain);
      redrawNav();
    });
    root.appendChild(chip);
  }
}

function gradeFromEco(score) {
  const s = Number(score || 0);
  if (s >= 75) return "A";
  if (s >= 65) return "B";
  if (s >= 50) return "C";
  if (s >= 35) return "D";
  if (s >= 20) return "E";
  if (s >= 5) return "F";
  return "G";
}

function redrawNav() {
  renderNavChips(lastNavPoints);
  drawNav(lastNavPoints);
}

function renderNavTop(items) {
  const root = $("navTop");
  if (!root) return;
  if (!items || !items.length) { root.textContent = "—"; return; }
  root.replaceChildren();
  for (const x of items.slice(0, 10)) {
    const raw = x.domain || "unknown";
    const low = String(raw).toLowerCase();
    if (!raw || low === "localhost" || low === "127.0.0.1") continue;
    const name = raw;
    const col = colorForApp(name);
    const mb = Number(x.mb || 0);
    const eco = Number(x.ecoIndexAvg || 0);
    const ghg = Number(x.ghgG || 0);
    const water = Number(x.waterCl || 0);
    const views = Number(x.views || 0);

    const row = document.createElement("div");
    row.className = "app-row";

    const dot = document.createElement("span");
    dot.className = "app-dot";
    dot.style.background = col.stroke;

    const n = document.createElement("div");
    n.className = "app-name mono";
    n.title = name;
    n.textContent = name;

    const m = document.createElement("div");
    m.className = "app-metrics mono small";
    m.textContent = `${mb.toFixed(1)} MB · Eco ${eco.toFixed(1)} (${gradeFromEco(eco)}) · ${ghg.toFixed(2)} gCO₂e · ${water.toFixed(2)} cl · ${views} vues`;

    row.appendChild(dot);
    row.appendChild(n);
    row.appendChild(m);
    root.appendChild(row);
  }
}

async function tick() {
  try {
    const topN = $("topN") ? Number($("topN").value || 8) : 8;
    const [s, r, ra, a, na, ns, nr, nt] = await Promise.all([
      fetch("/api/state", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/recent", { cache: "no-store" }).then(res => res.json()),
      fetch(`/api/recent_apps?top=${encodeURIComponent(topN)}`, { cache: "no-store" }).then(res => res.json()),
      fetch("/api/apps", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/net_apps", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/nav/state", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/nav/recent", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/nav/top?top=10", { cache: "no-store" }).then(res => res.json()),
    ]);
    setOnline(true, "Connecté");

    $("watts").textContent = fmt(s.watts, 1);
    $("kwh").textContent = fmt(s.totalKwh, 4);
    const machineCo2 = Number(s.totalCo2g || 0);
    const navCo2 = Number(ns.totalGhgG || 0);
    const fabCo2 = Number(s.fabricationCo2g || 0); // part session (allocation)
    const totalCo2 = machineCo2 + navCo2 + fabCo2;

    $("co2g").textContent = fmt(machineCo2, 2);
    if ($("lifeYears")) $("lifeYears").textContent = fmt(Number(s.deviceLifetimeYears || 0), 0);
    if ($("fabAvgPerHour")) $("fabAvgPerHour").textContent = fmt(Number(s.fabricationHourlyCo2g || 0), 2);
    if ($("fabTotal2")) $("fabTotal2").textContent = `~${fmt(Number(s.fabricationTotalKgCo2 || 0), 0)} kgCO₂e`;
    if ($("co2gGlobal")) $("co2gGlobal").textContent = fmt(totalCo2, 2);
    if ($("pillMachine")) $("pillMachine").textContent = `Machine ${fmt(machineCo2, 2)} g`;
    if ($("pillNav")) $("pillNav").textContent = `Navigation ${fmt(navCo2, 2)} g`;
    if ($("pillFab")) $("pillFab").textContent = `Fabrication ${fmt(fabCo2, 2)} g`;
    $("fg").textContent = s.process || "—";
    $("fgTitle").textContent = s.title || "—";
    $("ts").textContent = new Date(s.ts * 1000).toLocaleTimeString();

    const batt = s.batteryPercent == null ? "—" : `${s.batteryPercent}%`;
    $("sys").textContent = `CPU ${fmt(s.cpuSystemPct,1)}% · RAM ${fmt(s.ramSystemPct,1)}% · Batterie ${batt}`;
    if ($("fabMethod")) {
      const perH = Number(s.fabricationHourlyCo2g || 0);
      $("fabMethod").textContent = `${s.fabricationMethod || "Fabrication: —"} · session ${fmt(Number(s.sessionHours || 0), 2)} h · ≈${fmt(perH, 2)} gCO₂/h`;
    }

    // Fabrication: fixe sur l'appareil, affichée aussi en gCO2/h (allocation).
    const totalFabG = safeNum(s.fabricationTotalGCo2, safeNum(s.fabricationTotalKgCo2, 0) * 1000);
    const currentPerH = safeNum(s.fabricationHourlyCo2g, 0);
    if ($("fabPerHour")) $("fabPerHour").textContent = fmt(currentPerH, 2);

    if ($("netNow")) $("netNow").textContent = fmt((Number(s.netInMbps || 0) + Number(s.netOutMbps || 0)), 2);
    if ($("netTotal")) $("netTotal").textContent = fmt((Number(s.totalNetInMb || 0) + Number(s.totalNetOutMb || 0)), 1);
    if ($("netCo2")) $("netCo2").textContent = fmt(Number(s.totalNetCo2g || 0), 2);

    const points = r.points || [];
    const series = ra.series || [];
    lastTotalPoints = points;
    lastSeries = series;
    renderChips(series);
    drawWattsTotalAndApps(points, series);
    drawPct(points);
    drawNet(points);

    renderTopApps(a.apps || []);
    renderNetApps((na && na.apps) ? na.apps : []);

    const latest = ns.latest || null;
    const navPoints = (nr && nr.points) ? nr.points : [];
    lastNavPoints = navPoints;
    const ecoAvg = Number(ns.ecoAvg || 0);
    if ($("navEcoAvg")) $("navEcoAvg").textContent = fmt(ecoAvg, 2);
    if ($("navEcoAvgGrade")) $("navEcoAvgGrade").textContent = gradeFromEco(ecoAvg);
    if ($("navEco")) $("navEco").textContent = latest ? fmt(Number(latest.ecoIndex || 0), 2) : "—";
    if ($("navGrade")) $("navGrade").textContent = latest ? String(latest.grade || "—") : "—";
    if ($("navGhg")) $("navGhg").textContent = fmt(Number(ns.totalGhgG || 0), 2);
    if ($("navWaterCl")) $("navWaterCl").textContent = fmt(Number(ns.totalWaterCl || 0), 2);
    if ($("navTech")) {
      if (!latest) $("navTech").textContent = "En attente d’une mesure… (ouvre une page et attends ~2s)";
      else $("navTech").textContent = `${latest.domain || "unknown"} · Req ${latest.req} · Taille ${fmt(latest.sizeKo, 0)} Ko · DOM ${latest.dom}`;
    }
    renderNavChips(navPoints);
    drawNav(navPoints);
    renderNavTop((nt && nt.items) ? nt.items : []);
  } catch {
    setOnline(false, "Déconnecté (l’app tourne ?)");
  }
}

// (simulateur retiré)

// Re-render immédiat quand on change les contrôles (sans attendre l’interval)
for (const id of ["topN", "showTotal"]) {
  const el = $(id);
  if (el) el.addEventListener("change", () => tick());
}

tick();
setInterval(tick, 1000);

