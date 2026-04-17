using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

internal static class Constants
{
    // facteur fixe (à rendre dynamique plus tard)
    public const double CO2_G_PER_KWH = 60.0;

    // Navigation (MVP) inspirée de GreenIT.
    //
    // Important:
    // - L'étude GreenIT ne fournit pas de facteur direct "par MB".
    // - Elle fournit en revanche une répartition des impacts du numérique mondial
    //   entre utilisateurs / réseau / centres informatiques.
    // - Comme ce dashboard mesure DEJA la machine locale séparément (CPU/RAM/réseau),
    //   on évite le double comptage en n'attribuant à la section "Navigation"
    //   que la part "service web" = réseau + data center.
    //
    // Répartition GreenIT 2019 (ordre de grandeur, tous impacts GES):
    // - Utilisateurs: 66 %
    // - Réseaux: 19 %
    // - Centres informatiques: 15 %
    // => part service web (réseau + DC) = 34 %
    //
    // Répartition GreenIT 2019 (ordre de grandeur, eau):
    // - Utilisateurs: 84 %
    // - Réseaux: 8 %
    // - Centres informatiques: 7 %
    // => part service web (réseau + DC) = 15 %
    //
    // Base "web total" simplifiée par MB, puis ramenée à la part service.
    public const double NAV_BASE_CO2_G_PER_MB = 1.1;       // gCO2e / MB (ordre de grandeur web)
    public const double NAV_BASE_WATER_ML_PER_MB = 13.5;   // mL / MB (ordre de grandeur web)
    public const double NAV_SERVICE_SHARE_CO2 = 0.34;      // GreenIT-inspired
    public const double NAV_SERVICE_SHARE_WATER = 0.15;    // GreenIT-inspired

    public const double NAV_CO2_G_PER_MB = NAV_BASE_CO2_G_PER_MB * NAV_SERVICE_SHARE_CO2;
    public const double NAV_WATER_ML_PER_MB = NAV_BASE_WATER_ML_PER_MB * NAV_SERVICE_SHARE_WATER;

    // Fabrication amortie (hypothèse générique pour un laptop type MacBook).
    // Ordre de grandeur ACV simplifié, affiché comme estimation et non comme mesure.
    public const double DEVICE_EMBODIED_CO2_KG = 300.0;       // kgCO2e sur tout le cycle de fabrication
    public const double DEVICE_LIFETIME_YEARS = 6.0;          // durée de vie cible
    public const double DEVICE_ACTIVE_HOURS_PER_DAY = 8.0;    // hypothèse d'usage
    public const double DEVICE_LIFETIME_HOURS = DEVICE_LIFETIME_YEARS * 365.0 * DEVICE_ACTIVE_HOURS_PER_DAY;
    public const double DEVICE_EMBODIED_CO2_G_PER_ACTIVE_HOUR = (DEVICE_EMBODIED_CO2_KG * 1000.0) / DEVICE_LIFETIME_HOURS;
}

record NavIngest(
    [property: JsonPropertyName("ts")] long ts,
    [property: JsonPropertyName("tabId")] int? tabId,
    [property: JsonPropertyName("url")] string? url,
    [property: JsonPropertyName("title")] string? title,
    [property: JsonPropertyName("domain")] string? domain,
    [property: JsonPropertyName("reason")] string? reason,
    [property: JsonPropertyName("bytes")] long bytes,
    [property: JsonPropertyName("durationMs")] long durationMs,
    [property: JsonPropertyName("dom")] int dom,
    [property: JsonPropertyName("req")] int req,
    [property: JsonPropertyName("sizeKo")] double sizeKo
);

record NavPoint(
    long ts,
    string domain,
    string url,
    int dom,
    int req,
    double sizeKo,
    double ecoIndex,
    string grade,
    double waterCl,
    double ghgG,
    double seconds
);
record NavDomainTotal(string domain, double mb, double seconds, double ecoIndexAvg, double ghgG, double waterCl, long views);

record SampleState(
    long ts,
    string app,
    string title,
    double cpuSystemPct,
    double ramSystemPct,
    double netInMbps,
    double netOutMbps,
    bool onAcPower,
    int? batteryPercent,
    double watts,
    double wattsIdle,
    double wattsCpu,
    double wattsRam,
    double wattsNet,
    double totalWh,
    double totalWhNet,
    double netInTotalBytes,
    double netOutTotalBytes,
    double fabricationCo2g,
    double sessionHours
)
{
    public double TotalKwh => totalWh / 1000.0;
    public double TotalCo2g => TotalKwh * Constants.CO2_G_PER_KWH;
    public double TotalNetInMb => netInTotalBytes / 1_000_000.0;
    public double TotalNetOutMb => netOutTotalBytes / 1_000_000.0;
    public double TotalNetCo2g => (totalWhNet / 1000.0) * Constants.CO2_G_PER_KWH;
}

record RecentPoint(
    long ts,
    double watts,
    double wattsIdle,
    double wattsCpu,
    double wattsRam,
    double wattsNet,
    string app,
    double cpuSystemPct,
    double ramSystemPct,
    double netInMbps,
    double netOutMbps,
    double co2g,
    (string app, double wattsAlloc, double co2gAlloc)[] apps,
    (string app, double inMbps, double outMbps)[] netApps
);
record AppTotal(string app, double wh, double co2g, double seconds);
record NetAppPoint(string app, double inMbps, double outMbps);

internal static class Program
{
    private const int SAMPLE_S = 5;
    private const int TOP_APPS_PER_SAMPLE = 10;
    private const int TOP_APPS_FOR_CHART = 8;

    // estimation non invasive : W ≈ W_idle + k_cpu * CPU%
    private const double W_IDLE = 6.0; // MacBook au repos typique (à calibrer)
    private const double K_CPU = 0.25; // W par %CPU (approx.)
    private const double K_RAM = 0.03; // W par %RAM (approx., très MVP)
    private const double K_NET = 0.03; // W par Mbps (approx., très MVP)

    // EcoIndex reference implementation (from ecoindex_node / ecoindex.fr algorithm)
    private static class EcoIndex
    {
        private static readonly double[] DomQuantiles =
        {
            0, 47, 75, 159, 233, 298, 358, 417, 476, 537, 603, 674, 753, 843, 949, 1076, 1237, 1459, 1801, 2479, 594601
        };

        private static readonly double[] ReqQuantiles =
        {
            0, 2, 15, 25, 34, 42, 49, 56, 63, 70, 78, 86, 95, 105, 117, 130, 147, 170, 205, 281, 3920
        };

        private static readonly double[] SizeQuantiles =
        {
            0, 1.37, 144.7, 319.53, 479.46, 631.97, 783.38, 937.91, 1098.62, 1265.47, 1448.32, 1648.27,
            1876.08, 2142.06, 2465.37, 2866.31, 3401.59, 4155.73, 5400.08, 8037.54, 223212.26
        };

        private static double CalculateIndex(double[] quantiles, double value)
        {
            for (var i = 1; i < quantiles.Length; i++)
            {
                if (value < quantiles[i])
                {
                    return (i - 1) + (value - quantiles[i - 1]) / (quantiles[i] - quantiles[i - 1]);
                }
            }
            return quantiles.Length - 1;
        }

        private static string GradeFromScore(double score)
        {
            // ecoindex_node uses the rounded score to determine grade
            var s = (int)Math.Round(score);
            return s switch
            {
                >= 75 => "A",
                >= 65 => "B",
                >= 50 => "C",
                >= 35 => "D",
                >= 20 => "E",
                >= 5 => "F",
                _ => "G"
            };
        }

        public static (double score, string grade, double ghgG, double waterCl) Get(int dom, int req, double sizeKo)
        {
            var domIndex = CalculateIndex(DomQuantiles, dom);
            var reqIndex = CalculateIndex(ReqQuantiles, req);
            var sizeIndex = CalculateIndex(SizeQuantiles, sizeKo);

            // Important: return non-rounded score (EcoIndex UI often shows decimals)
            var score = 100.0 - (5.0 * (3.0 * domIndex + 2.0 * reqIndex + sizeIndex) / 6.0);

            // EcoIndex footprint modulation (ecoindex_node)
            var ghg = 2.0 + 2.0 * (50.0 - score) / 100.0;   // gCO2e / view
            var water = 3.0 + 3.0 * (50.0 - score) / 100.0; // cl / view

            // round to 2 decimals
            ghg = Math.Round(ghg, 2);
            water = Math.Round(water, 2);
            score = Math.Round(score, 2);

            return (score, GradeFromScore(score), ghg, water);
        }
    }

    public static async Task Main()
    {
        var sessionStartedAt = DateTimeOffset.UtcNow;
        double totalWh = 0;
        double totalWhNet = 0;
        double netInTotalBytes = 0;
        double netOutTotalBytes = 0;

        var stateLock = new object();
        var recent = new Queue<RecentPoint>(capacity: 120);
        var appTotals = new Dictionary<string, (double wh, double seconds)>(StringComparer.OrdinalIgnoreCase);
        var netAppTotals = new Dictionary<string, (double inBytes, double outBytes)>(StringComparer.OrdinalIgnoreCase);

        var navRecent = new Queue<NavPoint>(capacity: 240); // ~20min si 5s
        // EcoIndex-like aggregation (per page view)
        var navDomainTotals = new Dictionary<string, (double sizeKo, double seconds, double ecoIndexSum, double ghgSum, double waterSum, long views)>(StringComparer.OrdinalIgnoreCase);
        NavPoint? navLatest = null;

        var latest = new SampleState(
            ts: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            app: "starting",
            title: "",
            cpuSystemPct: 0,
            ramSystemPct: 0,
            netInMbps: 0,
            netOutMbps: 0,
            onAcPower: true,
            batteryPercent: null,
            watts: 0,
            wattsIdle: W_IDLE,
            wattsCpu: 0,
            wattsRam: 0,
            wattsNet: 0,
            totalWh: 0,
            totalWhNet: 0,
            netInTotalBytes: 0,
            netOutTotalBytes: 0,
            fabricationCo2g: 0,
            sessionHours: 0
        );

        string csvPath = Path.Combine(Environment.CurrentDirectory, "samples.csv");
        using var csv = new StreamWriter(csvPath, append: false, encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        csv.WriteLine("ts,app,title,cpu_system_pct,ram_system_pct,net_in_mbps,net_out_mbps,net_in_mb_total,net_out_mb_total,on_ac,battery_pct,watts_est,watts_idle,watts_cpu,watts_ram,watts_net,co2g,co2g_net_total");
        csv.Flush();

        var (lastInBytes, lastOutBytes) = GetNetBytes();
        var lastNetT = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var httpTask = RunWebServerAsync(
            url: "http://127.0.0.1:8787",
            wwwroot: wwwroot,
            getState: () => { lock (stateLock) return latest; },
            getRecent: () => { lock (stateLock) return recent.ToArray(); },
            getApps: () =>
            {
                lock (stateLock)
                {
                    return appTotals
                        .Select(kv =>
                        {
                            var wh = kv.Value.Item1;
                            var co2g = (wh / 1000.0) * Constants.CO2_G_PER_KWH;
                            return new AppTotal(kv.Key, wh, co2g, kv.Value.Item2);
                        })
                        .OrderByDescending(a => a.wh)
                        .Take(12)
                        .ToArray();
                }
            },
            getNetApps: () =>
            {
                lock (stateLock)
                {
                    return netAppTotals
                        .Select(kv => new
                        {
                            app = kv.Key,
                            inMb = kv.Value.inBytes / 1_000_000.0,
                            outMb = kv.Value.outBytes / 1_000_000.0,
                            totalMb = (kv.Value.inBytes + kv.Value.outBytes) / 1_000_000.0,
                        })
                        .OrderByDescending(x => x.totalMb)
                        .Take(12)
                        .ToArray();
                }
            },
            ingestNav: (NavIngest e) =>
            {
                var url = (e.url ?? "").Trim();
                var domain = (e.domain ?? "").Trim();
                if (string.IsNullOrWhiteSpace(domain))
                {
                    try { domain = new Uri(url).Host; } catch { domain = "unknown"; }
                }
                if (string.IsNullOrWhiteSpace(domain)) domain = "unknown";

                // EcoIndex: DOM / req / sizeKo -> score + grade + eau (cl) + GES (gCO2e)
                // On privilégie les événements "vue de page" (load+2s, spa-nav) pour éviter le double comptage.
                // MAIS: si l'extension n'a pas encore été rechargée, `reason` peut être vide -> on accepte quand même
                // pour ne pas bloquer l'affichage.
                var reason = (e.reason ?? "").Trim();
                var isPageView = string.IsNullOrEmpty(reason) ||
                                 reason.Equals("load+2s", StringComparison.OrdinalIgnoreCase) ||
                                 reason.Equals("spa-nav", StringComparison.OrdinalIgnoreCase);
                if (!isPageView) return;

                var dom = Math.Max(0, e.dom);
                var req = Math.Max(0, e.req);
                var sizeKo = Math.Max(0, e.sizeKo);
                var seconds = Math.Max(0, e.durationMs) / 1000.0;

                var eco = EcoIndex.Get(dom, req, sizeKo);
                var ts = e.ts > 0 ? e.ts : DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                lock (stateLock)
                {
                    navLatest = new NavPoint(
                        ts: ts,
                        domain: domain,
                        url: url,
                        dom: dom,
                        req: req,
                        sizeKo: sizeKo,
                        ecoIndex: eco.score,
                        grade: eco.grade,
                        waterCl: eco.waterCl,
                        ghgG: eco.ghgG,
                        seconds: seconds
                    );
                    navRecent.Enqueue(navLatest);
                    while (navRecent.Count > 240) navRecent.Dequeue();

                    var cur = navDomainTotals.TryGetValue(domain, out var t) ? t : (0.0, 0.0, 0.0, 0.0, 0.0, 0L);
                    cur.Item1 += sizeKo;
                    cur.Item2 += seconds;
                    cur.Item3 += eco.score;
                    cur.Item4 += eco.ghgG;
                    cur.Item5 += eco.waterCl;
                    cur.Item6 += 1;
                    navDomainTotals[domain] = cur;
                }
            },
            getNavState: () =>
            {
                lock (stateLock)
                {
                    var views = navDomainTotals.Values.Sum(v => v.views);
                    var totalKo = navDomainTotals.Values.Sum(v => v.sizeKo);
                    var totalMb = totalKo / 1024.0;
                    var totalGhgG = navDomainTotals.Values.Sum(v => v.ghgSum);
                    var totalWaterCl = navDomainTotals.Values.Sum(v => v.waterSum);
                    var ecoAvg = views > 0 ? navDomainTotals.Values.Sum(v => v.ecoIndexSum) / views : 0;
                    return new
                    {
                        latest = navLatest,
                        views,
                        totalMb,
                        totalGhgG,
                        totalWaterCl,
                        ecoAvg
                    };
                }
            },
            getNavRecent: () =>
            {
                lock (stateLock) return navRecent.ToArray();
            },
            getNavTop: (int topN) =>
            {
                lock (stateLock)
                {
                    return navDomainTotals
                        .Select(kv =>
                        {
                            var v = kv.Value;
                            var mb = v.sizeKo / 1024.0;
                            var ecoAvg = v.views > 0 ? v.ecoIndexSum / v.views : 0;
                            return new NavDomainTotal(kv.Key, mb, v.seconds, ecoAvg, v.ghgSum, v.waterSum, v.views);
                        })
                        .OrderByDescending(x => x.mb)
                        .Take(Math.Clamp(topN, 1, 30))
                        .ToArray();
                }
            },
            token: cts.Token
        );

        Console.WriteLine("Carbon MVP macOS — CSV: samples.csv — dashboard: http://127.0.0.1:8787 — stop: Ctrl+C");

        while (!cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(SAMPLE_S), cts.Token);
            }
            catch (TaskCanceledException)
            {
                break;
            }

            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var (app, title) = GetFrontmostApp();
            var cpuSystemPct = GetSystemCpuPercentFallback();
            var ramPct = GetRamPercentFallback();
            var (onAc, battPct) = GetPowerStatus();

            // Réseau (delta sur compteurs cumulés)
            var nowNetT = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var dtNetS = Math.Max(0.001, (nowNetT - lastNetT) / 1000.0);
            lastNetT = nowNetT;
            var (inBytes, outBytes) = GetNetBytes();
            var inDelta = inBytes - lastInBytes;
            var outDelta = outBytes - lastOutBytes;
            var inBps = inDelta / dtNetS;
            var outBps = outDelta / dtNetS;
            lastInBytes = inBytes;
            lastOutBytes = outBytes;
            if (inBps < 0) inBps = 0;
            if (outBps < 0) outBps = 0;
            var netInMbps = (inBps * 8.0) / 1_000_000.0;
            var netOutMbps = (outBps * 8.0) / 1_000_000.0;
            if (inDelta < 0) inDelta = 0;
            if (outDelta < 0) outDelta = 0;
            netInTotalBytes += inDelta;
            netOutTotalBytes += outDelta;

            var wattsIdle = W_IDLE;
            var wattsCpu = Math.Max(0.0, K_CPU * cpuSystemPct);
            var wattsRam = Math.Max(0.0, K_RAM * ramPct);
            var wattsNet = Math.Max(0.0, K_NET * (netInMbps + netOutMbps));
            var watts = Math.Max(0.0, wattsIdle + wattsCpu + wattsRam + wattsNet);
            var wh = watts * (SAMPLE_S / 3600.0);
            totalWh += wh;
            var co2g = (wh / 1000.0) * Constants.CO2_G_PER_KWH;
            var whNet = wattsNet * (SAMPLE_S / 3600.0);
            totalWhNet += whNet;
            var sessionHours = (DateTimeOffset.UtcNow - sessionStartedAt).TotalHours;
            var fabricationCo2g = sessionHours * Constants.DEVICE_EMBODIED_CO2_G_PER_ACTIVE_HOUR;

            // Répartition par app (toutes les apps): on lit les %CPU par commande (ps),
            // puis on alloue la part variable (CPU/RAM/Réseau) proportionnellement.
            var cpuByApp = GetCpuByCommand();
            var sumCpu = cpuByApp.Values.Sum();
            if (sumCpu <= 0) sumCpu = 1;

            var topNow = cpuByApp
                .OrderByDescending(kv => kv.Value)
                .Take(TOP_APPS_PER_SAMPLE)
                .Select(kv =>
                {
                    var share = kv.Value / sumCpu;
                    var wattsAlloc = Math.Max(0.0, share * (wattsCpu + wattsRam + wattsNet));
                    var whAlloc = wattsAlloc * (SAMPLE_S / 3600.0);
                    var co2gAlloc = (whAlloc / 1000.0) * Constants.CO2_G_PER_KWH;
                    return (app: kv.Key, wattsAlloc, co2gAlloc, whAlloc);
                })
                .ToArray();

            static string Esc(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";
            var netInMbTotal = netInTotalBytes / 1_000_000.0;
            var netOutMbTotal = netOutTotalBytes / 1_000_000.0;
            var co2gNetTotal = (totalWhNet / 1000.0) * Constants.CO2_G_PER_KWH;
            csv.WriteLine($"{ts},{Esc(app)},{Esc(title)},{cpuSystemPct:F2},{ramPct:F1},{netInMbps:F3},{netOutMbps:F3},{netInMbTotal:F3},{netOutMbTotal:F3},{(onAc ? 1 : 0)},{(battPct.HasValue ? battPct.Value.ToString() : "")},{watts:F2},{wattsIdle:F2},{wattsCpu:F2},{wattsRam:F2},{wattsNet:F2},{co2g:F6},{co2gNetTotal:F6}");
            csv.Flush();

            lock (stateLock)
            {
                var netAppsNow = GetNetAppsMbps();
                foreach (var x in netAppsNow)
                {
                    var inB = (x.inMbps * 1_000_000.0 / 8.0) * SAMPLE_S;
                    var outB = (x.outMbps * 1_000_000.0 / 8.0) * SAMPLE_S;
                    var cur = netAppTotals.TryGetValue(x.app, out var t) ? t : (0.0, 0.0);
                    cur.Item1 += inB;
                    cur.Item2 += outB;
                    netAppTotals[x.app] = cur;
                }

                latest = new SampleState(
                    ts: ts,
                    app: app,
                    title: title,
                    cpuSystemPct: cpuSystemPct,
                    ramSystemPct: ramPct,
                    netInMbps: netInMbps,
                    netOutMbps: netOutMbps,
                    onAcPower: onAc,
                    batteryPercent: battPct,
                    watts: watts,
                    wattsIdle: wattsIdle,
                    wattsCpu: wattsCpu,
                    wattsRam: wattsRam,
                    wattsNet: wattsNet,
                    totalWh: totalWh,
                    totalWhNet: totalWhNet,
                    netInTotalBytes: netInTotalBytes,
                    netOutTotalBytes: netOutTotalBytes,
                    fabricationCo2g: fabricationCo2g,
                    sessionHours: sessionHours
                );

                recent.Enqueue(new RecentPoint(
                    ts, watts, wattsIdle, wattsCpu, wattsRam, wattsNet, app, cpuSystemPct, ramPct, netInMbps, netOutMbps, co2g,
                    apps: topNow.Select(x => (x.app, x.wattsAlloc, x.co2gAlloc)).ToArray(),
                    netApps: netAppsNow.Select(x => (x.app, x.inMbps, x.outMbps)).ToArray()
                ));
                while (recent.Count > 120) recent.Dequeue();

                // Totaux par app sur la base de l'allocation (pas seulement foreground)
                foreach (var x in topNow)
                {
                    var cur = appTotals.TryGetValue(x.app, out var t) ? t : (0.0, 0.0);
                    cur.Item1 += x.whAlloc;
                    cur.Item2 += SAMPLE_S;
                    appTotals[x.app] = cur;
                }
            }
        }

        try { await httpTask; } catch { /* ignore */ }
    }

    private static async Task RunWebServerAsync(
        string url,
        string wwwroot,
        Func<SampleState> getState,
        Func<RecentPoint[]> getRecent,
        Func<AppTotal[]> getApps,
        Func<object[]> getNetApps,
        Action<NavIngest> ingestNav,
        Func<object> getNavState,
        Func<NavPoint[]> getNavRecent,
        Func<int, NavDomainTotal[]> getNavTop,
        CancellationToken token
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(url);
        var app = builder.Build();

        // CORS très permissif pour l’extension (origin chrome-extension://...)
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
            ctx.Response.Headers["Access-Control-Allow-Methods"] = "GET,POST,OPTIONS";
            ctx.Response.Headers["Access-Control-Allow-Headers"] = "content-type";
            if (HttpMethods.IsOptions(ctx.Request.Method))
            {
                ctx.Response.StatusCode = 204;
                return;
            }
            await next();
        });

        app.MapGet("/api/state", () =>
        {
            var s = getState();
            return Results.Json(new
            {
                ts = s.ts,
                process = s.app,
                title = s.title,
                category = "autre",
                cpuSystemPct = s.cpuSystemPct,
                ramSystemPct = s.ramSystemPct,
                netInMbps = s.netInMbps,
                netOutMbps = s.netOutMbps,
                onAcPower = s.onAcPower,
                batteryPercent = s.batteryPercent,
                watts = s.watts,
                wattsIdle = s.wattsIdle,
                wattsCpu = s.wattsCpu,
                wattsRam = s.wattsRam,
                wattsNet = s.wattsNet,
                totalWh = s.totalWh,
                totalKwh = s.TotalKwh,
                totalCo2g = s.TotalCo2g,
                totalNetInMb = s.TotalNetInMb,
                totalNetOutMb = s.TotalNetOutMb,
                totalNetCo2g = s.TotalNetCo2g,
                fabricationCo2g = s.fabricationCo2g,
                fabricationHourlyCo2g = Constants.DEVICE_EMBODIED_CO2_G_PER_ACTIVE_HOUR,
                sessionHours = s.sessionHours,
                fabricationTotalKgCo2 = Constants.DEVICE_EMBODIED_CO2_KG,
                fabricationTotalGCo2 = Constants.DEVICE_EMBODIED_CO2_KG * 1000.0,
                fabricationLifetimeHours = Constants.DEVICE_LIFETIME_HOURS,
                deviceLifetimeYears = Constants.DEVICE_LIFETIME_YEARS,
                deviceActiveHoursPerDay = Constants.DEVICE_ACTIVE_HOURS_PER_DAY,
                fabricationMethod = $"Total appareil ~{Constants.DEVICE_EMBODIED_CO2_KG:0} kgCO2e, amorti sur {Constants.DEVICE_LIFETIME_YEARS:0} ans (≈{Constants.DEVICE_ACTIVE_HOURS_PER_DAY:0} h/j)",
                gpuSystemPct = (double?)null,
            });
        });

        app.MapGet("/api/recent", () =>
        {
            var points = getRecent().Select(p => new
            {
                ts = p.ts,
                watts = p.watts,
                wattsIdle = p.wattsIdle,
                wattsCpu = p.wattsCpu,
                wattsRam = p.wattsRam,
                wattsNet = p.wattsNet,
                app = p.app,
                cpuSystemPct = p.cpuSystemPct,
                ramSystemPct = p.ramSystemPct,
                netInMbps = p.netInMbps,
                netOutMbps = p.netOutMbps,
                gpuSystemPct = (double?)null,
                co2g = p.co2g,
            });
            return Results.Json(new { points });
        });

        app.MapGet("/api/net_apps", () =>
        {
            var apps = getNetApps();
            return Results.Json(new { apps });
        });

        app.MapPost("/api/nav/ingest", async (HttpRequest req) =>
        {
            try
            {
                var e = await req.ReadFromJsonAsync<NavIngest>();
                if (e is null) return Results.BadRequest(new { ok = false });
                ingestNav(e);
                return Results.Json(new { ok = true });
            }
            catch
            {
                return Results.BadRequest(new { ok = false });
            }
        });

        app.MapGet("/api/nav/state", () => Results.Json(getNavState()));
        app.MapGet("/api/nav/recent", () =>
        {
            var points = getNavRecent();
            return Results.Json(new { points });
        });
        app.MapGet("/api/nav/top", (int? top) =>
        {
            var n = (top is null or <= 0) ? 10 : top.Value;
            var items = getNavTop(n);
            return Results.Json(new { items });
        });

        app.MapGet("/api/recent_apps", (int? top) =>
        {
            var topN = (top is null or <= 0) ? TOP_APPS_FOR_CHART : Math.Clamp(top.Value, 1, 20);
            var rec = getRecent();
            var totals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in rec)
            {
                foreach (var a in p.apps)
                {
                    totals[a.app] = totals.TryGetValue(a.app, out var v) ? (v + a.wattsAlloc) : a.wattsAlloc;
                }
            }

            var selected = totals
                .OrderByDescending(kv => kv.Value)
                .Take(topN)
                .Select(kv => kv.Key)
                .ToArray();

            var series = selected.Select(name =>
            {
                var pts = rec.Select(p =>
                {
                    var match = p.apps.FirstOrDefault(x => string.Equals(x.app, name, StringComparison.OrdinalIgnoreCase));
                    return new { ts = p.ts, watts = match.wattsAlloc, co2g = match.co2gAlloc };
                });
                return new { app = name, points = pts };
            });

            return Results.Json(new { apps = selected, series });
        });

        app.MapGet("/api/apps", () =>
        {
            var apps = getApps();
            return Results.Json(new { apps });
        });

        if (Directory.Exists(wwwroot))
        {
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = new PhysicalFileProvider(wwwroot) });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = new PhysicalFileProvider(wwwroot) });
        }
        else
        {
            app.MapGet("/", () => Results.Text($"wwwroot introuvable: {wwwroot}", "text/plain; charset=utf-8"));
        }

        Console.WriteLine($"HTTP (Kestrel): {url}");
        await app.RunAsync(token);
    }

    private static (string app, string title) GetFrontmostApp()
    {
        // Solution la plus "non invasive" sans binding Cocoa: AppleScript.
        // Si l'app n'a pas les droits d'accessibilité, le titre peut être vide.
        var appName = RunCapture("osascript", "-e \"tell application \\\"System Events\\\" to get name of first application process whose frontmost is true\"")
            .Trim();
        if (string.IsNullOrWhiteSpace(appName)) appName = "unknown";

        var title = RunCapture("osascript", "-e \"tell application \\\"System Events\\\" to get name of front window of (first application process whose frontmost is true)\"")
            .Trim();

        return (appName, title);
    }

    private static (bool onAc, int? batteryPct) GetPowerStatus()
    {
        // pmset -g batt -> "Now drawing from 'AC Power'" / "'Battery Power'" + pourcentage
        var txt = RunCapture("pmset", "-g batt");
        var onAc = txt.Contains("AC Power", StringComparison.OrdinalIgnoreCase);

        int? pct = null;
        var idx = txt.IndexOf('%');
        if (idx > 0)
        {
            var start = idx - 1;
            while (start >= 0 && char.IsDigit(txt[start])) start--;
            var num = txt[(start + 1)..idx];
            if (int.TryParse(num, out var p)) pct = p;
        }

        return (onAc, pct);
    }

    private static double GetSystemCpuPercentFallback()
    {
        // On somme %CPU de tous les process puis on normalise par nb de cœurs.
        // C'est une approximation mais très portable.
        var coresTxt = RunCapture("sysctl", "-n hw.ncpu").Trim();
        _ = int.TryParse(coresTxt, out var cores);
        if (cores <= 0) cores = 1;

        var ps = RunCapture("ps", "-A -o %cpu=");
        double sum = 0;
        foreach (var line in ps.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                sum += v;
        }
        var pct = sum / cores;
        if (pct < 0) pct = 0;
        if (pct > 100) pct = 100;
        return pct;
    }

    private static double GetRamPercentFallback()
    {
        // vm_stat + memsize -> approx. (used = total - free - speculative)
        var memTxt = RunCapture("sysctl", "-n hw.memsize").Trim();
        if (!double.TryParse(memTxt, out var totalBytes) || totalBytes <= 0) return 0;

        var vm = RunCapture("vm_stat", "");
        var pageSize = 4096.0;
        var pIdx = vm.IndexOf("page size of", StringComparison.OrdinalIgnoreCase);
        if (pIdx >= 0)
        {
            // ex: "Mach Virtual Memory Statistics: (page size of 16384 bytes)"
            var digits = new string(vm.Skip(pIdx).Take(120).Where(char.IsDigit).ToArray());
            if (double.TryParse(digits, out var ps) && ps > 0) pageSize = ps;
        }

        long free = ParseVmStat(vm, "Pages free");
        long spec = ParseVmStat(vm, "Pages speculative");
        var freeBytes = (free + spec) * pageSize;
        var usedBytes = Math.Max(0, totalBytes - freeBytes);
        var pct = (usedBytes / totalBytes) * 100.0;
        if (pct < 0) pct = 0;
        if (pct > 100) pct = 100;
        return pct;
    }

    private static long ParseVmStat(string vm, string key)
    {
        // line: "Pages free:                               12345."
        foreach (var line in vm.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.TrimStart().StartsWith(key, StringComparison.OrdinalIgnoreCase)) continue;
            var digits = new string(line.Where(char.IsDigit).ToArray());
            if (long.TryParse(digits, out var n)) return n;
        }
        return 0;
    }

    private static string RunCapture(string fileName, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var stdout = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            p.WaitForExit(2000);
            return stdout ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static Dictionary<string, double> GetCpuByCommand()
    {
        // ps -Aww -o pid=,command=,%cpu=
        // On évite comm (souvent tronqué) et on prend le 1er token de "command" (chemin binaire).
        // %cpu peut utiliser une virgule selon locale, on force invariant.
        var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var txt = RunCapture("ps", "-Aww -o pid=,command=,%cpu=");
        if (string.IsNullOrWhiteSpace(txt)) return result;

        foreach (var line in txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // format attendu: "<pid> <command...> <cpu>"
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length < 3) continue;

            // pid
            if (!int.TryParse(parts[0], out _)) continue;

            // cpu = dernier token
            var cpuTxt = parts[^1];

            // command = tokens [1..^2], on prend le 1er token (chemin binaire)
            var exe = parts[1];
            var comm = Path.GetFileName(exe);
            if (string.IsNullOrWhiteSpace(comm)) comm = exe;
            comm = comm.Trim();
            if (string.IsNullOrWhiteSpace(comm)) continue;

            if (!double.TryParse(
                    cpuTxt.Replace(',', '.'),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var cpu))
                continue;

            if (cpu <= 0) continue;
            result[comm] = result.TryGetValue(comm, out var v) ? (v + cpu) : cpu;
        }

        return result;
    }

    private static (long inBytes, long outBytes) GetNetBytes()
    {
        // netstat -ibn : compteurs cumulés par interface.
        // On somme Ibytes/Obytes en excluant loopback.
        var txt = RunCapture("netstat", "-ibn");
        if (string.IsNullOrWhiteSpace(txt)) return (0, 0);

        var lines = txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return (0, 0);

        var header = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var idxName = Array.FindIndex(header, h => h.Equals("Name", StringComparison.OrdinalIgnoreCase));
        var idxIbytes = Array.FindIndex(header, h => h.Equals("Ibytes", StringComparison.OrdinalIgnoreCase));
        var idxObytes = Array.FindIndex(header, h => h.Equals("Obytes", StringComparison.OrdinalIgnoreCase));
        if (idxName < 0 || idxIbytes < 0 || idxObytes < 0) return (0, 0);

        long inSum = 0;
        long outSum = 0;

        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length <= Math.Max(idxObytes, Math.Max(idxIbytes, idxName))) continue;
            var name = parts[idxName];
            if (name.StartsWith("lo", StringComparison.OrdinalIgnoreCase)) continue;

            if (long.TryParse(parts[idxIbytes], out var ib)) inSum += ib;
            if (long.TryParse(parts[idxObytes], out var ob)) outSum += ob;
        }

        return (inSum, outSum);
    }

    private static NetAppPoint[] GetNetAppsMbps()
    {
        // nettop en CSV delta (1s) : bytes_in/out par process sur la dernière seconde.
        // C'est la méthode la plus “non invasive” pour estimer quel process fait du réseau.
        var txt = RunCapture("nettop", "-P -L 1 -x -d -s 1 -n");
        if (string.IsNullOrWhiteSpace(txt)) return Array.Empty<NetAppPoint>();

        var lines = txt.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length < 2) return Array.Empty<NetAppPoint>();

        // En-tête attendu:
        // time,process,interface,state,bytes_in,bytes_out,...
        var header = lines[0].Split(',', StringSplitOptions.TrimEntries);
        var idxProc = Array.FindIndex(header, h => h.Equals("process", StringComparison.OrdinalIgnoreCase));
        var idxIn = Array.FindIndex(header, h => h.Equals("bytes_in", StringComparison.OrdinalIgnoreCase));
        var idxOut = Array.FindIndex(header, h => h.Equals("bytes_out", StringComparison.OrdinalIgnoreCase));
        // Sur certains macOS, la colonne "process" existe mais n'est pas nommée (header vide) : elle est en position 1.
        if (idxProc < 0) idxProc = 1;
        if (idxProc < 0 || idxIn < 0 || idxOut < 0) return Array.Empty<NetAppPoint>();

        var acc = new Dictionary<string, (double inB, double outB)>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split(',', StringSplitOptions.None);
            if (parts.Length <= Math.Max(idxOut, Math.Max(idxIn, idxProc))) continue;

            var proc = parts[idxProc].Trim();
            if (string.IsNullOrWhiteSpace(proc)) continue;
            // proc ressemble souvent à "Google Chrome H.42843" ou "mDNSResponder.216"
            var name = proc;
            var dot = proc.LastIndexOf('.');
            if (dot > 0) name = proc[..dot];
            name = name.Trim();
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (!double.TryParse(parts[idxIn], out var inB)) inB = 0;
            if (!double.TryParse(parts[idxOut], out var outB)) outB = 0;
            if (inB < 0) inB = 0;
            if (outB < 0) outB = 0;

            var cur = acc.TryGetValue(name, out var t) ? t : (0.0, 0.0);
            cur.Item1 += inB;
            cur.Item2 += outB;
            acc[name] = cur;
        }

        // Conversion bytes/s -> Mbps (nettop -d -s 1 => delta sur ~1s)
        return acc
            .Select(kv => new NetAppPoint(
                kv.Key,
                inMbps: (kv.Value.inB * 8.0) / 1_000_000.0,
                outMbps: (kv.Value.outB * 8.0) / 1_000_000.0
            ))
            .OrderByDescending(x => x.inMbps + x.outMbps)
            .Take(12)
            .ToArray();
    }
}

