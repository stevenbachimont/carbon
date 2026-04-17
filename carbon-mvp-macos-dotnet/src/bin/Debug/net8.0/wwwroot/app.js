const $ = (id) => document.getElementById(id);

function setOnline(ok, msg) {
  $("dot").classList.toggle("ok", ok);
  $("status").textContent = msg;
}

function fmt(n, digits = 2) {
  if (n === null || n === undefined || Number.isNaN(n)) return "—";
  return Number(n).toFixed(digits);
}

function colorForApp(app) {
  const s = String(app || "unknown");
  let h = 0;
  for (let i = 0; i < s.length; i++) h = (h * 31 + s.charCodeAt(i)) >>> 0;
  const hue = h % 360;
  return `hsla(${hue}, 85%, 60%, 0.22)`;
}

function drawAppTimeline(ctx, points, xScale, h) {
  if (!points || points.length < 2) return;
  let start = 0;
  while (start < points.length) {
    const app = points[start].app || points[start].process || "unknown";
    let end = start + 1;
    while (end < points.length && (points[end].app || points[end].process || "unknown") === app) end++;
    const x0 = xScale(points[start].ts);
    const x1 = xScale(points[Math.min(end - 1, points.length - 1)].ts);
    const w = Math.max(2, x1 - x0);
    ctx.fillStyle = colorForApp(app);
    ctx.fillRect(x0, 12, w, h - 24);
    start = end;
  }
}

function drawWatts(points) {
  const c = $("chart");
  const ctx = c.getContext("2d");
  const w = c.width, h = c.height;
  ctx.clearRect(0, 0, w, h);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue("--card").trim() || "rgba(255,255,255,.06)";
  ctx.fillRect(0, 0, w, h);
  if (!points || points.length < 2) return;

  const xs = points.map(p => p.ts);
  const ys = points.map(p => p.watts);
  const minY = Math.min(...ys);
  const maxY = Math.max(...ys);
  const padY = (maxY - minY) * 0.15 + 1;
  const y0 = minY - padY;
  const y1 = maxY + padY;

  const minX = xs[0], maxX = xs[xs.length - 1];
  const xScale = (t) => (maxX === minX) ? 12 : ((t - minX) / (maxX - minX)) * (w - 24) + 12;
  const yScale = (v) => (y1 === y0) ? h/2 : h - (((v - y0) / (y1 - y0)) * (h - 24) + 12);

  // Timeline colorée par app au premier plan
  drawAppTimeline(ctx, points, xScale, h);

  ctx.strokeStyle = "rgba(255,255,255,.10)";
  for (let i = 0; i <= 4; i++) {
    const yy = 12 + (i * (h - 24)) / 4;
    ctx.beginPath(); ctx.moveTo(12, yy); ctx.lineTo(w - 12, yy); ctx.stroke();
  }

  ctx.strokeStyle = getComputedStyle(document.documentElement).getPropertyValue("--accent").trim() || "#7aa2ff";
  ctx.lineWidth = 2;
  ctx.beginPath();
  ctx.moveTo(xScale(xs[0]), yScale(ys[0]));
  for (let i = 1; i < points.length; i++) ctx.lineTo(xScale(xs[i]), yScale(ys[i]));
  ctx.stroke();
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

async function tick() {
  try {
    const [s, r, a] = await Promise.all([
      fetch("/api/state", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/recent", { cache: "no-store" }).then(res => res.json()),
      fetch("/api/apps", { cache: "no-store" }).then(res => res.json()),
    ]);
    setOnline(true, "Connecté");

    $("watts").textContent = fmt(s.watts, 1);
    $("kwh").textContent = fmt(s.totalKwh, 4);
    $("co2g").textContent = fmt(s.totalCo2g, 2);
    $("fg").textContent = s.process || "—";
    $("fgTitle").textContent = s.title || "—";
    $("ts").textContent = new Date(s.ts * 1000).toLocaleTimeString();

    const batt = s.batteryPercent == null ? "—" : `${s.batteryPercent}%`;
    $("sys").textContent = `CPU ${fmt(s.cpuSystemPct,1)}% · RAM ${fmt(s.ramSystemPct,1)}% · Batterie ${batt}`;

    const points = r.points || [];
    drawWatts(points);
    drawPct(points);

    const apps = (a.apps || []);
    const lines = apps.map(x => {
      const wh = Number(x.wh || 0);
      const kwh = wh / 1000;
      return `${(x.app || "unknown").padEnd(16, " ").slice(0,16)}  ${kwh.toFixed(4)} kWh  ${(Number(x.co2g || 0)).toFixed(2)} gCO₂`;
    });
    $("apps").textContent = lines.length ? lines.join("\n") : "—";
  } catch {
    setOnline(false, "Déconnecté (l’app tourne ?)");
  }
}

tick();
setInterval(tick, 1000);

