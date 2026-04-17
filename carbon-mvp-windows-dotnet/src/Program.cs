using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

internal static class Constants
{
    public const double CO2_G_PER_KWH = 60.0;
}

record SampleState(
    long ts,
    int pid,
    string process,
    string title,
    string category,
    double cpuPct,
    double watts,
    double totalWh,
    double cpuSystemPct,
    double ramUsedMb,
    double ramSystemPct,
    double? gpuSystemPct,
    bool onAcPower,
    int? batteryPercent
)
{
    public double TotalKwh => totalWh / 1000.0;
    public double TotalCo2g => TotalKwh * Constants.CO2_G_PER_KWH;
}

record RecentPoint(
    long ts,
    double watts,
    string app,
    double cpuSystemPct,
    double ramSystemPct,
    double? gpuSystemPct,
    double co2g
);

record AppTotal(string app, double wh, double co2g, double seconds);

static class Win32
{
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [StructLayout(LayoutKind.Sequential)]
    public struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus; // 0 = Offline, 1 = Online, 255 = Unknown
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
}

internal static class Program
{
    // Estimation "universelle" (grossière) :
    // W ≈ W_idle + k_cpu * CPU% (CPU% ici = 0..100 tous cœurs)
    private const int SAMPLE_S = 5;
    private const double W_IDLE = 12.0;
    private const double K_CPU = 0.35;

    public static async Task Main()
    {
        double totalWh = 0;
        var cpuLastByPid = new Dictionary<int, (TimeSpan cpu, DateTime t)>();
        var sysCpu = new SystemCpuMeter();

        string csvPath = Path.Combine(Environment.CurrentDirectory, "samples.csv");
        using var csv = new StreamWriter(csvPath, append: false, encoding: new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        csv.WriteLine("ts,pid,process,title,category,cpu_pct,watts_est,cpu_system_pct,ram_used_mb,ram_system_pct,gpu_system_pct,on_ac,battery_pct,co2g");
        csv.Flush();

        var stateLock = new object();
        SampleState latest = new(
            ts: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            pid: 0,
            process: "starting",
            title: "",
            category: "autre",
            cpuPct: 0,
            watts: 0,
            totalWh: 0,
            cpuSystemPct: 0,
            ramUsedMb: 0,
            ramSystemPct: 0,
            gpuSystemPct: null,
            onAcPower: true,
            batteryPercent: null
        );

        var recent = new Queue<RecentPoint>(capacity: 120); // ~10 min @ 5s
        var appTotals = new Dictionary<string, (double wh, double seconds)>(StringComparer.OrdinalIgnoreCase);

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
            token: cts.Token
        );

        Console.WriteLine("Carbon MVP Windows (EXE) — CSV: samples.csv — dashboard: http://127.0.0.1:8787 — stop: Ctrl+C");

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

            var now = DateTime.UtcNow;
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var (pid, title) = GetForegroundPidTitle();

            string procName = "unknown";
            double cpuPct = 0.0;

            try
            {
                using var p = Process.GetProcessById(pid);
                procName = p.ProcessName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? p.ProcessName : (p.ProcessName + ".exe");

                // CPU% = deltaProcCpu / (dt * nbCores) * 100
                var curCpu = p.TotalProcessorTime;
                if (cpuLastByPid.TryGetValue(pid, out var last))
                {
                    var dt = (now - last.t).TotalSeconds;
                    if (dt > 0.001)
                    {
                        var deltaCpu = (curCpu - last.cpu).TotalSeconds;
                        cpuPct = (deltaCpu / (dt * Environment.ProcessorCount)) * 100.0;
                        if (cpuPct < 0) cpuPct = 0;
                        if (cpuPct > 100) cpuPct = 100;
                    }
                }
                cpuLastByPid[pid] = (curCpu, now);
            }
            catch
            {
                // ignore (process peut disparaître)
            }

            var category = Classify(procName, title);
            var cpuSystemPct = sysCpu.GetCpuPercent();
            var (ramUsedMb, ramPct) = GetMemoryUsage();
            double? gpuPct = null;
            var (onAc, battPct) = GetPowerStatus();

            var watts = Math.Max(0.0, W_IDLE + (K_CPU * cpuPct));
            var wh = watts * (SAMPLE_S / 3600.0);
            totalWh += wh;
            var co2g = (wh / 1000.0) * Constants.CO2_G_PER_KWH;

            static string Esc(string s) => "\"" + (s ?? "").Replace("\"", "\"\"") + "\"";

            csv.WriteLine($"{ts},{pid},{Esc(procName)},{Esc(title)},{category},{cpuPct:F2},{watts:F2},{cpuSystemPct:F2},{ramUsedMb:F1},{ramPct:F1},{(gpuPct.HasValue ? gpuPct.Value.ToString("F1") : "")},{(onAc ? 1 : 0)},{(battPct.HasValue ? battPct.Value.ToString() : "")},{co2g:F6}");
            csv.Flush();

            lock (stateLock)
            {
                latest = new SampleState(
                    ts: ts,
                    pid: pid,
                    process: procName,
                    title: title,
                    category: category,
                    cpuPct: cpuPct,
                    watts: watts,
                    totalWh: totalWh,
                    cpuSystemPct: cpuSystemPct,
                    ramUsedMb: ramUsedMb,
                    ramSystemPct: ramPct,
                    gpuSystemPct: null,
                    onAcPower: onAc,
                    batteryPercent: battPct
                );

                recent.Enqueue(new RecentPoint(ts, watts, procName, cpuSystemPct, ramPct, null, co2g));
                while (recent.Count > 120) recent.Dequeue();

                var cur = appTotals.TryGetValue(procName, out var t) ? t : (0.0, 0.0);
                cur.Item1 += wh;
                cur.Item2 += SAMPLE_S;
                appTotals[procName] = cur;
            }

            if (ts % 60 < SAMPLE_S)
            {
                var totalKwh = totalWh / 1000.0;
                var totalCo2g = totalKwh * Constants.CO2_G_PER_KWH;
                Console.WriteLine($"Total: {totalKwh:F4} kWh ≈ {totalCo2g:F2} gCO2");
            }
        }

        try { await httpTask; } catch { /* ignore */ }
    }

    private static (int pid, string title) GetForegroundPidTitle()
    {
        var hwnd = Win32.GetForegroundWindow();
        var sb = new StringBuilder(512);
        _ = Win32.GetWindowText(hwnd, sb, sb.Capacity);
        _ = Win32.GetWindowThreadProcessId(hwnd, out var pid);
        return ((int)pid, sb.ToString());
    }

    private static string Classify(string procName, string title)
    {
        var n = (procName ?? "").ToLowerInvariant();
        var t = (title ?? "").ToLowerInvariant();

        if (n is "zoom.exe" or "teams.exe" or "webexmta.exe") return "visio";
        if (n is "chrome.exe" or "msedge.exe" or "firefox.exe" or "brave.exe" or "opera.exe")
        {
            if (t.Contains("meet") || t.Contains("teams") || t.Contains("zoom")) return "visio";
            return "web";
        }
        if (n is "winword.exe" or "excel.exe" or "powerpnt.exe" or "onenote.exe") return "bureautique";
        if (n is "outlook.exe" or "thunderbird.exe") return "email";
        return "autre";
    }

    private static async Task RunWebServerAsync(
        string url,
        string wwwroot,
        Func<SampleState> getState,
        Func<RecentPoint[]> getRecent,
        Func<AppTotal[]> getApps,
        CancellationToken token
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(url);

        var app = builder.Build();

        app.MapGet("/api/state", () =>
        {
            var s = getState();
            return Results.Json(new
            {
                ts = s.ts,
                pid = s.pid,
                process = s.process,
                title = s.title,
                category = s.category,
                cpuPct = s.cpuPct,
                watts = s.watts,
                totalWh = s.totalWh,
                totalKwh = s.TotalKwh,
                totalCo2g = s.TotalCo2g,
                cpuSystemPct = s.cpuSystemPct,
                ramUsedMb = s.ramUsedMb,
                ramSystemPct = s.ramSystemPct,
                gpuSystemPct = s.gpuSystemPct,
                onAcPower = s.onAcPower,
                batteryPercent = s.batteryPercent
            });
        });

        app.MapGet("/api/recent", () =>
        {
            var points = getRecent();
            return Results.Json(new { points });
        });

        app.MapGet("/api/apps", () =>
        {
            var apps = getApps();
            return Results.Json(new { apps });
        });

        if (Directory.Exists(wwwroot))
        {
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                FileProvider = new PhysicalFileProvider(wwwroot),
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(wwwroot),
                ServeUnknownFileTypes = false,
            });
        }
        else
        {
            app.MapGet("/", () => Results.Text($"wwwroot introuvable: {wwwroot}", "text/plain; charset=utf-8"));
        }

        Console.WriteLine($"HTTP (Kestrel): {url}");
        await app.RunAsync(token);
    }

    private static (double ramUsedMb, double ramPct) GetMemoryUsage()
    {
        var ms = new Win32.MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<Win32.MEMORYSTATUSEX>() };
        if (!Win32.GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0)
        {
            return (0, 0);
        }
        var used = ms.ullTotalPhys - ms.ullAvailPhys;
        var usedMb = used / (1024.0 * 1024.0);
        var pct = (used / (double)ms.ullTotalPhys) * 100.0;
        return (usedMb, pct);
    }

    private static (bool onAc, int? batteryPct) GetPowerStatus()
    {
        if (!Win32.GetSystemPowerStatus(out var s))
        {
            return (true, null);
        }

        bool onAc = s.ACLineStatus == 1;
        int? pct = s.BatteryLifePercent == 255 ? null : s.BatteryLifePercent;
        return (onAc, pct);
    }
}

internal sealed class SystemCpuMeter
{
    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private bool _hasLast;

    public double GetCpuPercent()
    {
        if (!Win32.GetSystemTimes(out var idle, out var kernel, out var user)) return 0;
        var idle64 = ToUInt64(idle);
        var kernel64 = ToUInt64(kernel);
        var user64 = ToUInt64(user);

        if (!_hasLast)
        {
            _lastIdle = idle64;
            _lastKernel = kernel64;
            _lastUser = user64;
            _hasLast = true;
            return 0;
        }

        var idleDelta = idle64 - _lastIdle;
        var kernelDelta = kernel64 - _lastKernel;
        var userDelta = user64 - _lastUser;

        _lastIdle = idle64;
        _lastKernel = kernel64;
        _lastUser = user64;

        var total = kernelDelta + userDelta;
        if (total == 0) return 0;

        // kernel inclut idle sur Windows, donc usage = (total - idle) / total
        var busy = total - idleDelta;
        var pct = (busy / (double)total) * 100.0;
        if (pct < 0) return 0;
        if (pct > 100) return 100;
        return pct;
    }

    private static ulong ToUInt64(Win32.FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
}
