using System.Diagnostics;
using System.Net;
using System.Security.Principal;
using System.Text.Json;
using FlowLedger.Application.History;
using FlowLedger.Application.Monitoring;
using FlowLedger.Application.Proxy;
using FlowLedger.Domain.Accounting;
using FlowLedger.Domain.Network;
using FlowLedger.Domain.Proxy;
using FlowLedger.Infrastructure.Windows.History;
using FlowLedger.Infrastructure.Windows.Monitoring;
using FlowLedger.Infrastructure.Windows.Proxy;
using FlowLedger.Web;

// FlowLedger local dashboard host. Loopback only; the controller secret is supplied
// locally (env var or UI) and kept in memory, never persisted. ETW starts only when
// the process is elevated; without elevation the dashboard still shows Clash data.

// Self-elevation: the Mihomo listener rows and the ETW layer are only fully visible
// to an elevated process, so a non-elevated launch relaunches itself once with runas.
// Original arguments are preserved (minus our own marker) so tray/headless behaviour
// survives the restart. Declining the UAC prompt falls through to degraded mode.
if (OperatingSystem.IsWindows() && !args.Contains("--elevated"))
{
    using var currentIdentity = System.Security.Principal.WindowsIdentity.GetCurrent();
    var currentIsAdmin = new System.Security.Principal.WindowsPrincipal(currentIdentity)
        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    if (!currentIsAdmin && Environment.ProcessPath is { } exePath)
    {
        try
        {
            var carried = string.Join(' ', args.Where(argument => argument != "--elevated"));
            var arguments = carried.Length == 0 ? "--elevated" : $"{carried} --elevated";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath)
            {
                Arguments = arguments,
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            });
            Environment.Exit(0);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // UAC declined: continue degraded; the UI states what is missing.
        }
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
// The dashboard port is picked dynamically: other software (proxy cores, IDE servers)
// may already hold 8940, and binding failures look like "connection refused" to the user.
var dashboardPort = FindFreeLoopbackPort(8940);
var dashboardAddress = $"http://127.0.0.1:{dashboardPort}";
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
// Content/Web roots are pinned to the executable directory above so any launcher CWD works.
builder.WebHost.UseUrls(dashboardAddress);
var app = builder.Build();
app.Use((context, next) =>
{
    context.Response.Headers["Cache-Control"] = "no-store";
    return next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

var gate = new SemaphoreSlim(1, 1);
var configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FlowLedger", "web-config.json");

// Precedence: explicit env var > persisted local file > defaults. The secret never leaves this machine.
string ReadInitial(ControllerSetting name, string fallback) => name switch
{
    ControllerSetting.Controller when Environment.GetEnvironmentVariable("FLOWLEDGER_CONTROLLER") is { Length: > 0 } env => env,
    ControllerSetting.Secret when Environment.GetEnvironmentVariable("FLOWLEDGER_CONTROLLER_SECRET") is { Length: > 0 } env => env,
    ControllerSetting.Port when int.TryParse(Environment.GetEnvironmentVariable("FLOWLEDGER_PROXY_PORT"), out var envPort) => envPort.ToString(),
    _ => fallback,
};

string controller = ReadInitial(ControllerSetting.Controller, "http://127.0.0.1:9097");
string secret = ReadInitial(ControllerSetting.Secret, "");
int proxyPort = int.TryParse(ReadInitial(ControllerSetting.Port, "7897"), out var configuredPort) ? configuredPort : 7897;
try
{
    if (File.Exists(configPath))
    {
        using var persisted = System.Text.Json.JsonDocument.Parse(File.ReadAllText(configPath));
        var root = persisted.RootElement;
        if (Environment.GetEnvironmentVariable("FLOWLEDGER_CONTROLLER") is not { Length: > 0 } &&
            root.TryGetProperty("controller", out var persistedController) && persistedController.GetString() is { Length: > 0 } persistedValue)
        {
            controller = persistedValue;
        }

        if (Environment.GetEnvironmentVariable("FLOWLEDGER_CONTROLLER_SECRET") is not { Length: > 0 } &&
            root.TryGetProperty("secret", out var persistedSecret))
        {
            secret = persistedSecret.GetString() ?? "";
        }

        if (Environment.GetEnvironmentVariable("FLOWLEDGER_PROXY_PORT") is not { Length: > 0 } &&
            root.TryGetProperty("port", out var persistedPort) && persistedPort.TryGetInt32(out var persistedPortValue) && persistedPortValue is > 0 and <= 65535)
        {
            proxyPort = persistedPortValue;
        }
    }
}
catch { /* malformed local file falls back to defaults; the UI can still correct it */ }

ClashProxySource? proxySource = null;
IApplicationTrafficSource? appSource = OperatingSystem.IsWindows() ? new WindowsApplicationTrafficSource() : null;
var processElevated = OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent())
    .IsInRole(WindowsBuiltInRole.Administrator);
DnsResolutionCache? dnsCache = null;
if (appSource is { } applicationSource && applicationSource.Read().State == ApplicationCaptureState.Running)
{
    Console.WriteLine("ETW application capture running.");
    try
    {
        var dnsMonitor = new DnsClientMonitor(Guid.NewGuid());
        dnsCache = new DnsResolutionCache();
        dnsMonitor.OnObserved += (domain, address) => dnsCache.Observe(domain, address, System.Diagnostics.Stopwatch.GetTimestamp());
        dnsMonitor.Start();
        Console.WriteLine("DNS observation running.");
    }
    catch { /* DNS layer is optional; direct endpoints stay IP-labelled */ }
}

var recorder = new HistoryRecorder(new SqliteHistoryStore(SqliteHistoryStore.DefaultPath));
var eventStore = new ConnectionEventStore(ConnectionEventStore.DefaultPath);
var logMonitor = new MihomoLogMonitor();
logMonitor.Restart(controller, secret);
var previousAppTotals = new Dictionary<string, ulong>();

var connectionTotals = new Dictionary<Guid, (DateTimeOffset Started, ulong Down, ulong Up)>();
var eventRecorded = new Dictionary<Guid, (ulong Down, ulong Up, string Host, string App, string Route, string Rule)>();
var seenConnectionIds = new HashSet<Guid>();
var directEndpoints = new Dictionary<string, (string App, string Remote, ulong Total, DirectPath Path)>();
var hostTotals = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
var routeTotals = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
var ruleTotals = new Dictionary<string, (string Rule, string Payload, ulong Down, ulong Up, uint Count)>();
var appTotals = new Dictionary<string, ulong>();
var appPaths = new Dictionary<string, HashSet<string>>();
ulong sessionDown = 0;
ulong sessionUp = 0;
long lastSampleTicks = 0;
string proxyVersion = "";
var speedSamples = new Queue<double>();
double speedDown = 0;
double speedUp = 0;
LiveStats? latest = null;
string proxyState = "Unavailable";
ProxyReadState proxyReadState = ProxyReadState.Unavailable;
int proxyErrorCode = 0;
string captureState = "Unavailable";
int pollCount = 0;

void ResetSession()
{
    connectionTotals.Clear();
    eventRecorded.Clear();
    seenConnectionIds.Clear();
    directEndpoints.Clear();
    hostTotals.Clear();
    routeTotals.Clear();
    appTotals.Clear();
    appPaths.Clear();
    sessionDown = sessionUp = 0;
    lastSampleTicks = 0;
    speedSamples.Clear();
    latest = null;
}

async Task PollOnceAsync()
{
    var readout = await ReadProxyAsync();
    var nowTicks = Stopwatch.GetTimestamp();
    proxyReadState = readout.State;
    proxyState = readout.State.ToString();
    proxyErrorCode = readout.ErrorCode;
    if (readout.State != ProxyReadState.Available || readout.Observation is not { } observation)
    {
        latest = new LiveStats(proxyState, proxyVersion, proxyErrorCode, 0, 0, sessionDown, sessionUp, speedDown, speedUp,
            speedSamples.ToArray(), [], [], [], captureState,
            appTotals.OrderByDescending(item => item.Value).Take(12).Select(item => new AppStat(item.Key, item.Value, [])).ToArray(), 0, [],
            logMonitor.Snapshot().Matched, logMonitor.Snapshot().Blocked, logMonitor.Snapshot().DialFailed, []);
        return;
    }

    if (!string.IsNullOrEmpty(readout.Version) && readout.Version != proxyVersion && proxyVersion.Length > 0)
    {
        ResetSession();
    }

    proxyVersion = string.IsNullOrEmpty(readout.Version) ? proxyVersion : readout.Version;
    var seconds = lastSampleTicks == 0 ? 0 : (nowTicks - lastSampleTicks) / (double)Stopwatch.Frequency;
    ulong nowDown = 0;
    ulong nowUp = 0;
    ulong downDeltaSum = 0;
    ulong upDeltaSum = 0;
    var hostDeltas = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
    var routeDeltas = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
    var ruleDeltas = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
    var events = new List<ConnectionEvent>();
    var rows = new List<ConnectionRow>();
    foreach (var connection in observation.Connections)
    {
        nowDown += connection.Total.ReceivedBytes;
        nowUp += connection.Total.SentBytes;
        var previous = connectionTotals.GetValueOrDefault(connection.Id);
        var downDelta = connection.Total.ReceivedBytes >= previous.Down ? connection.Total.ReceivedBytes - previous.Down : 0;
        var upDelta = connection.Total.SentBytes >= previous.Up ? connection.Total.SentBytes - previous.Up : 0;
        connectionTotals[connection.Id] = (connection.Started, connection.Total.ReceivedBytes, connection.Total.SentBytes);
        downDeltaSum += downDelta;
        upDeltaSum += upDelta;
        // 次数语义 = 新建连接（mihomo 接受并发起转发的连接），不是字节增量事件。
        var isNewConnection = seenConnectionIds.Add(connection.Id);
        var connectionCount = isNewConnection ? 1u : 0u;
        if (downDelta == 0 && upDelta == 0 && previous.Started == default) { continue; }

        var host = !string.IsNullOrEmpty(connection.Host) ? connection.Host
            : !string.IsNullOrEmpty(connection.Destination) ? connection.Destination : "unknown";
        var route = connection.Route switch
        {
            ProxyRoute.CoreDirect => "DIRECT",
            ProxyRoute.CoreProxy => "PROXY",
            _ => "UNKNOWN",
        };
        var rawApp = connection.Owner?.Name ?? "unknown";
        var ruleLabel = string.IsNullOrEmpty(connection.Rule) ? route : $"{connection.Rule} · {connection.RulePayload}";
        var hostEntry = hostDeltas.GetValueOrDefault(host);
        hostDeltas[host] = (hostEntry.Down + downDelta, hostEntry.Up + upDelta, hostEntry.Count + connectionCount);
        var routeEntry = routeDeltas.GetValueOrDefault(route);
        routeDeltas[route] = (routeEntry.Down + downDelta, routeEntry.Up + upDelta, routeEntry.Count + connectionCount);
        var ruleKey = string.IsNullOrEmpty(connection.Rule) ? route : $"{connection.Rule} · {connection.RulePayload}";
        var ruleEntry = ruleDeltas.GetValueOrDefault(ruleKey);
        ruleDeltas[ruleKey] = (ruleEntry.Down + downDelta, ruleEntry.Up + upDelta, ruleEntry.Count + connectionCount);
        if (downDelta > 0 || upDelta > 0)
        {
            events.Add(new ConnectionEvent(DateTimeOffset.Now, host, rawApp, route, ruleLabel, downDelta, upDelta, AppPathFor(rawApp)));
            eventRecorded[connection.Id] = (connection.Total.ReceivedBytes, connection.Total.SentBytes, host, rawApp, route, ruleLabel);
        }

        rows.Add(new ConnectionRow(connection.Id, host, rawApp,
            connection.Ingress == ProxyIngress.Tun ? "tun" : "proxy", route,
            connection.Total.ReceivedBytes, connection.Total.SentBytes, connection.Started.ToLocalTime(),
            string.IsNullOrEmpty(connection.Rule) ? "" : $"{connection.Rule} · {connection.RulePayload}"));
    }

    var liveIds = observation.Connections.Select(item => item.Id).ToHashSet();
    var closingEvents = new List<ConnectionEvent>();
    foreach (var stale in connectionTotals.Keys.Where(id => !liveIds.Contains(id)).ToList())
    {
        var final = connectionTotals[stale];
        if (eventRecorded.TryGetValue(stale, out var recorded))
        {
            var downRest = final.Down >= recorded.Down ? final.Down - recorded.Down : 0;
            var upRest = final.Up >= recorded.Up ? final.Up - recorded.Up : 0;
            if (downRest > 0 || upRest > 0)
            {
                closingEvents.Add(new ConnectionEvent(DateTimeOffset.Now, recorded.Host, recorded.App, recorded.Route, recorded.Rule, downRest, upRest, AppPathFor(recorded.App)));
            }
        }

        connectionTotals.Remove(stale);
        eventRecorded.Remove(stale);
    }
    if (closingEvents.Count > 0) { await eventStore.InsertAsync(closingEvents); }
    if (events.Count > 0) { await eventStore.InsertAsync(events); }

    if (seconds > 0.2)
    {
        // Per-connection deltas are monotonic even when connections close, unlike the
        // live-connections sum which drops when a socket disappears.
        speedDown = downDeltaSum / seconds;
        speedUp = upDeltaSum / seconds;
        speedSamples.Enqueue(speedDown + speedUp);
        while (speedSamples.Count > 90) { speedSamples.Dequeue(); }
        sessionDown += downDeltaSum;
        sessionUp += upDeltaSum;
    }

    lastSampleTicks = nowTicks;
    pollCount++;

    foreach (var (host, delta) in hostDeltas)
    {
        var entry = hostTotals.GetValueOrDefault(host);
        hostTotals[host] = (entry.Down + delta.Down, entry.Up + delta.Up, entry.Count + delta.Count);
        recorder.Add("proxy-hosts", HistoryLayer.Domain, host, host, new TrafficVolume(delta.Down, delta.Up));
    }

    foreach (var (route, delta) in routeDeltas)
    {
        var entry = routeTotals.GetValueOrDefault(route);
        routeTotals[route] = (entry.Down + delta.Down, entry.Up + delta.Up, entry.Count + delta.Count);
        recorder.Add("proxy-routes", HistoryLayer.Domain, route, route, new TrafficVolume(delta.Down, delta.Up));
    }

    foreach (var (ruleKey, delta) in ruleDeltas)
    {
        var parts = ruleKey.Split(" · ", 2);
        var entry = ruleTotals.GetValueOrDefault(ruleKey);
        ruleTotals[ruleKey] = (parts[0], parts.Length > 1 ? parts[1] : "", entry.Down + delta.Down, entry.Up + delta.Up, entry.Count + delta.Count);
        recorder.Add("proxy-rules", HistoryLayer.Domain, ruleKey, ruleKey, new TrafficVolume(delta.Down, delta.Up));
    }

    if (appSource is { } applicationSource && applicationSource.Read() is { } applicationSnapshot)
    {
        captureState = applicationSnapshot.State.ToString();

        // Task-manager style grouping: roll helper children (webviews, browser subprocesses)
        // up to their nearest live ancestor so one application appears as one row.
        var byPid = new Dictionary<int, (string Name, int ParentPid)>();
        foreach (var process in applicationSnapshot.Ledger.Processes)
        {
            byPid.TryAdd(process.ProcessId, (process.Name, process.ParentPid));
        }

        string RootName(int pid)
        {
            var current = pid;
            for (var hop = 0; hop < 16 && byPid.TryGetValue(current, out var entry); hop++)
            {
                if (entry.ParentPid == 0 || !byPid.ContainsKey(entry.ParentPid)) { return entry.Name; }
                current = entry.ParentPid;
            }

            return byPid.GetValueOrDefault(pid).Name;
        }

        var appCurrent = new List<(string Key, string Label, TrafficVolume Cumulative)>();
        foreach (var process in applicationSnapshot.Ledger.Processes)
        {
            var total = process.Traffic.Tcp4.ReceivedBytes + process.Traffic.Tcp4.SentBytes
                + process.Traffic.Tcp6.ReceivedBytes + process.Traffic.Tcp6.SentBytes
                + process.Traffic.Udp4.ReceivedBytes + process.Traffic.Udp4.SentBytes
                + process.Traffic.Udp6.ReceivedBytes + process.Traffic.Udp6.SentBytes;
            var group = RootName(process.ProcessId);
            appTotals[group] = appTotals.GetValueOrDefault(group) + total;
            if (!string.IsNullOrWhiteSpace(process.ExecutablePath))
            {
                if (!appPaths.TryGetValue(group, out var paths)) { appPaths[group] = paths = []; }
                paths.Add(process.ExecutablePath);
            }
            appCurrent.Add((group, group, new TrafficVolume(appTotals[group], 0)));
        }

        recorder.AddTotal("applications", HistoryLayer.Application, appCurrent);

        // Windows-global layer: distinct non-loopback endpoints per application.
        foreach (var endpoint in (applicationSnapshot.Direct?.Endpoints ?? Array.Empty<DirectEndpoint>()))
        {
            var total = endpoint.Traffic.ReceivedBytes + endpoint.Traffic.SentBytes;
            if (total == 0) { continue; }
            var remote = endpoint.Remote;
            var colon = remote.LastIndexOf(':');
            var address = colon > 0 ? remote[..colon] : remote;
            var port = colon > 0 ? remote[(colon + 1)..] : "";
            // Attach domain only from DNS evidence with a live TTL; otherwise keep the IP.
            var domain = dnsCache?.Resolve(address) ?? "";
            var display = domain.Length > 0 ? $"{domain}:{port}" : remote;
            var path = InferDirectPath(endpoint.App, port);
            directEndpoints[$"{endpoint.App}|{display}"] =
                (endpoint.App, display, directEndpoints.GetValueOrDefault($"{endpoint.App}|{display}").Total + total, path);
        }
    }

    latest = new LiveStats(proxyState, proxyVersion, proxyErrorCode, nowDown, nowUp, sessionDown, sessionUp, speedDown, speedUp,
        speedSamples.ToArray(),
        hostTotals.OrderByDescending(item => item.Value.Down + item.Value.Up).Take(12)
            .Select(item => new HostStat(item.Key, item.Value.Down, item.Value.Up, item.Value.Count)).ToArray(),
        routeTotals.OrderByDescending(item => item.Value.Down + item.Value.Up).Take(8)
            .Select(item => new RouteStat(item.Key, item.Value.Down, item.Value.Up, item.Value.Count)).ToArray(),
        rows.OrderByDescending(row => row.Down + row.Up).ToArray(),
        captureState,
        appTotals.OrderByDescending(item => item.Value).Take(12)
            .Select(item => new AppStat(item.Key, item.Value, appPaths.GetValueOrDefault(item.Key)?.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray() ?? [])).ToArray(),
        observation.Connections.Count,
        ruleTotals.Values.OrderByDescending(item => item.Down + item.Up).Take(12)
            .Select(item => new RuleStat($"{item.Rule} · {item.Payload}", item.Down, item.Up, item.Count)).ToArray(),
        logMonitor.Snapshot().Matched, logMonitor.Snapshot().Blocked, logMonitor.Snapshot().DialFailed,
        directEndpoints.Values.OrderByDescending(item => item.Total).Take(12)
            .Select(item => new DirectStat(item.App, item.Remote, item.Total, item.Path)).ToArray());
}

async Task<ProxyReadout> ReadProxyAsync()
{
    await gate.WaitAsync();
    try
    {
        proxySource ??= new ClashProxySource(controller, secret, proxyPort);
        return await proxySource.ReadAsync();
    }
    finally { gate.Release(); }
}

_ = Task.Run(async () =>
{
    while (true)
    {
        try { await PollOnceAsync(); }
        catch { /* keep polling; state surfaces in the UI */ }
        await Task.Delay(2000);
    }
});

_ = Task.Run(async () =>
{
    while (true)
    {
        try { await recorder.FlushAsync(); }
        catch { /* storage failures retry on the next flush */ }
        await Task.Delay(TimeSpan.FromSeconds(15));
    }
});

_ = Task.Run(async () =>
{
    while (true)
    {
        try { await eventStore.PruneAsync(); }
        catch { /* pruning retries on the next cycle */ }
        await Task.Delay(TimeSpan.FromHours(6));
    }
});

var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

app.MapGet("/api/live", () => Results.Json(latest, jsonOptions));

app.MapGet("/api/dns", () => Results.Json(new
{
    cacheEntries = dnsCache?.Count ?? 0,
    dnsMonitorRunning = dnsCache is not null,
}, jsonOptions));

app.MapGet("/api/diag", () =>
{
    var reader = new WindowsTcpOwners();
    var snapshot = reader.Read();
    var portStats = snapshot.Rows.Where(row => row.LocalPort is 9097 or 7897)
        .GroupBy(row => (row.LocalPort, row.State))
        .Select(group => new { localPort = group.Key.LocalPort, state = group.Key.State, count = group.Count(), pids = group.Select(row => row.Process?.ProcessId).Distinct().ToArray() })
        .OrderBy(item => item.localPort).ThenBy(item => item.state).ToArray();
    var stateHistogram = snapshot.Rows.GroupBy(row => row.State).Select(group => new { state = group.Key, count = group.Count() }).OrderBy(item => item.state);

    string identityProbe;
    try
    {
        var candidate = snapshot.Rows.FirstOrDefault(item => item.LocalPort == 9097 && item.State == 2);
        var pid = candidate?.RawPid ?? 0;
        if (pid == 0) { identityProbe = "no listener row"; }
        else
        {
            var mihomo = System.Diagnostics.Process.GetProcessById(pid);
            string start;
            try { start = mihomo.StartTime.ToString("HH:mm:ss"); }
            catch (Exception startError) { start = startError.GetType().Name + ":" + startError.HResult; }
            identityProbe = $"pid={pid} name={mihomo.ProcessName} start={start} user={Environment.UserName} elevated={new System.Security.Principal.WindowsPrincipal(System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)}";
        }
    }
    catch (Exception probeError) { identityProbe = probeError.GetType().Name + ":" + probeError.Message; }

    return Results.Json(new
    {
        available = snapshot.Available,
        rows = snapshot.Rows.Count,
        core = snapshot.Controller(9097)?.ProcessId,
        owner = snapshot.Controller(7897)?.ProcessId,
        state = proxyState,
        portStats,
        identityProbe,
    }, jsonOptions);
});

static DirectPath InferDirectPath(string app, string port)
{
    // Proxy-tunnel heuristics: known proxy process names plus well-known proxy ports
    // (1080 SOCKS, 7890/7891/7892 Clash mixed, 8388 VLESS, 10808/10809 v2ray).
    var lower = app.ToLowerInvariant();
    var isProxyProcess = lower.Contains("verge-mihomo") || lower.Contains("mihomo") ||
        lower.Contains("clash") || lower.Contains("v2ray") || lower.Contains("xray") ||
        lower.Contains("sing-box") || lower.Contains("sing_box") || lower.Contains("naive");
    if (isProxyProcess) { return DirectPath.OtherProxy; }
    if (port is "1080" or "7890" or "7891" or "7892" or "8388" or "10808" or "10809" or "2080" or "8080") { return DirectPath.OtherProxy; }
    return DirectPath.Direct;
}

static bool CanOpenReadWrite(string path)
{
    if (!File.Exists(path)) { return false; }
    try
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        return stream.CanRead && stream.CanWrite;
    }
    catch { return false; }
}

app.MapGet("/api/quality", () =>
{
    var owners = new WindowsTcpOwners().Read();
    var report = DataQualityAssessor.Assess(new DataQualityInput(
        processElevated,
        appSource?.Read(),
        proxyReadState,
        proxyVersion,
        proxyErrorCode,
        controller,
        owners.Controller(9097)?.ProcessId,
        owners.Controller(proxyPort)?.ProcessId,
        latest?.Active ?? 0,
        dnsCache is not null,
        dnsCache?.Count ?? 0,
        CanOpenReadWrite(SqliteHistoryStore.DefaultPath),
        CanOpenReadWrite(ConnectionEventStore.DefaultPath)));
    return Results.Json(report, jsonOptions);
});

app.MapPost("/api/config", async (HttpContext context) =>
{
    using var payload = await JsonDocument.ParseAsync(context.Request.Body);
    var newController = controller;
    if (payload.RootElement.TryGetProperty("controller", out var c) && c.GetString() is { } value &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && IPAddress.TryParse(uri.Host, out var address) && IPAddress.IsLoopback(address))
    {
        newController = value;
    }

    var newSecret = payload.RootElement.TryGetProperty("secret", out var s) ? (s.GetString() ?? "") : secret;
    var newPort = payload.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var parsed) && parsed is > 0 and <= 65535 ? parsed : proxyPort;
    await gate.WaitAsync();
    try
    {
        if (proxySource is not null) { await proxySource.DisposeAsync(); proxySource = null; }
        controller = newController; secret = newSecret; proxyPort = newPort;
        logMonitor.Restart(controller, secret);
        ResetSession();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, System.Text.Json.JsonSerializer.Serialize(new { controller, secret, port = proxyPort }, jsonOptions));
        }
        catch { /* persistence is best-effort; the running session keeps working */ }
    }
    finally { gate.Release(); }
    return Results.Json(new { ok = true }, jsonOptions);
});

app.MapGet("/api/drill/domain", async (string name) =>
{
    var (apps, recent, down, up, count) = await eventStore.QueryDomainAsync(name);
    return Results.Json(new { name, count, down, up, apps, recent }, jsonOptions);
});

app.MapGet("/api/overview", async (int minutes, int bucket = 0) =>
{
    var todayStart = DateTimeOffset.Now.Date;
    var sinceForRange = minutes switch
    {
        15 => DateTimeOffset.Now.AddMinutes(-15),
        60 => DateTimeOffset.Now.AddHours(-1),
        360 => DateTimeOffset.Now.AddHours(-6),
        _ => todayStart,
    };
    var bucketSeconds = bucket is >= 15 and <= 3600 ? bucket : minutes switch
    {
        15 => 60,
        60 => 300,
        360 => 1800,
        _ => 3600,
    };
    var rows = await eventStore.ReadSinceAsync(todayStart.ToString("O"));
    var inRange = rows.Where(row => row.Unix >= sinceForRange.ToUnixTimeSeconds()).ToArray();

    uint conns = (uint)rows.Count;
    ulong traffic = rows.Aggregate(0UL, (sum, row) => sum + row.Down + row.Up);
    uint domains = (uint)rows.Select(row => row.Host).Distinct().Count();
    uint apps = (uint)rows.Select(row => row.App).Distinct().Count();

    var appRank = rows.GroupBy(row => row.App)
        .Select(group => new { name = group.Key, down = group.Aggregate(0UL, (s, r) => s + r.Down), up = group.Aggregate(0UL, (s, r) => s + r.Up), count = (uint)group.Count() })
        .OrderByDescending(item => item.down + item.up).Take(8).ToArray();
    var domainRank = rows.GroupBy(row => row.Host)
        .Select(group => new { name = group.Key, down = group.Aggregate(0UL, (s, r) => s + r.Down), up = group.Aggregate(0UL, (s, r) => s + r.Up), count = (uint)group.Count() })
        .OrderByDescending(item => item.down + item.up).Take(8).ToArray();

    var ratio = inRange.GroupBy(row => row.Route)
        .Select(group => new { route = group.Key, bytes = group.Aggregate(0UL, (s, r) => s + r.Down + r.Up) }).ToArray();

    var trend = inRange.GroupBy(row => row.Unix / bucketSeconds * bucketSeconds)
        .Select(group => new
        {
            unix = group.Key,
            down = group.Aggregate(0UL, (s, r) => s + r.Down),
            up = group.Aggregate(0UL, (s, r) => s + r.Up),
        })
        .OrderBy(item => item.unix)
        .Select(item => new { label = DateTimeOffset.FromUnixTimeSeconds(item.unix).ToLocalTime().ToString("HH:mm"), down = item.down, up = item.up })
        .ToArray();

    return Results.Json(new
    {
        today = new { conns, traffic, domains, apps },
        apps = appRank,
        domains = domainRank,
        ratio,
        trend,
        bucketSeconds,
    }, jsonOptions);
});

app.MapGet("/api/drill/app", async (string name) =>
{
    var (hosts, recent, down, up, count) = await eventStore.QueryAppAsync(name);
    return Results.Json(new { name, count, down, up, hosts, recent }, jsonOptions);
});

app.MapGet("/api/history/streams", () =>
{
    try
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(SqliteHistoryStore.DefaultPath))
        {
            return Results.Json(new { exists = false, streams = Array.Empty<object>() }, jsonOptions);
        }

        var store = new SqliteHistoryStore(SqliteHistoryStore.DefaultPath);
        store.Initialize();
        var streams = store.GetStreams().Select(stream => new { id = stream.Id, layer = stream.Layer.ToString(), name = stream.Name }).ToArray();
        return Results.Json(new { exists = true, streams }, jsonOptions);
    }
    catch
    {
        return Results.Json(new { exists = false, streams = Array.Empty<object>() }, jsonOptions);
    }
});

app.MapGet("/api/history/report", (string stream, int days) =>
{
    if (!OperatingSystem.IsWindows() || !File.Exists(SqliteHistoryStore.DefaultPath)) { return Results.Json(new { exists = false }, jsonOptions); }
    var boundedDays = Math.Clamp(days is 0 ? 7 : days, 1, 90);
    try
    {
        var store = new SqliteHistoryStore(SqliteHistoryStore.DefaultPath);
        store.Initialize();
        var untilUtc = DateTimeOffset.Now;
        var fromUtc = untilUtc.AddDays(-boundedDays);
        var query = new HistoryQuery(stream, fromUtc, untilUtc, GroupByLabel: true);
        var readout = store.Read(query);
        var zone = TimeZoneInfo.Local;
        var dayRows = new Dictionary<DateOnly, (ulong Down, ulong Up)>();
        var entityRows = new Dictionary<string, (string Label, ulong Down, ulong Up)>();
        // 24h x 7d heatmap matrix, local time, Monday-first.
        var hours = new ulong[24 * 7];
        var weekDays = new string[7] { "", "", "", "", "", "", "" };
        foreach (var fact in readout.Facts)
        {
            var local = TimeZoneInfo.ConvertTime(fact.CapturedAt, zone).DateTime;
            var day = DateOnly.FromDateTime(local);
            var dayEntry = dayRows.GetValueOrDefault(day);
            dayRows[day] = (dayEntry.Down + fact.Traffic.ReceivedBytes, dayEntry.Up + fact.Traffic.SentBytes);
            var entity = entityRows.GetValueOrDefault(fact.Label);
            entityRows[fact.Label] = (fact.Label, entity.Down + fact.Traffic.ReceivedBytes, entity.Up + fact.Traffic.SentBytes);
            var dow = ((int)local.DayOfWeek + 6) % 7;
            var names = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
            if (weekDays[dow].Length == 0) { weekDays[dow] = $"{names[dow]} {day.ToString("dd")}"; }
            hours[local.Hour * 7 + dow] += fact.Traffic.ReceivedBytes + fact.Traffic.SentBytes;
        }

        return Results.Json(new
        {
            exists = true,
            stream,
            days = dayRows.OrderBy(item => item.Key).Select(item => new { date = item.Key.ToString("MM-dd"), down = item.Value.Down, up = item.Value.Up }).ToArray(),
            top = entityRows.Values.OrderByDescending(item => item.Down + item.Up).Take(10)
                .Select(item => new { label = item.Label, down = item.Down, up = item.Up }).ToArray(),
            heatmap = new { hours, weekDays },
        }, jsonOptions);
    }
    catch (Exception ex)
    {
        return Results.Json(new { exists = false, error = ex.GetType().Name + ": " + ex.Message }, jsonOptions);
    }
});

app.MapGet("/api/history/csv", (string stream, int days) =>
{
    if (!OperatingSystem.IsWindows() || !File.Exists(SqliteHistoryStore.DefaultPath)) { return Results.Json(new { exists = false }, jsonOptions); }
    var boundedDays = Math.Clamp(days is 0 ? 7 : days, 1, 90);
    try
    {
        var store = new SqliteHistoryStore(SqliteHistoryStore.DefaultPath);
        store.Initialize();
        var untilUtc = DateTimeOffset.Now;
        var fromUtc = untilUtc.AddDays(-boundedDays);
        var query = new HistoryQuery(stream, fromUtc, untilUtc, GroupByLabel: true);
        var readout = store.Read(query);
        var zone = TimeZoneInfo.Local;
        var entityRows = new Dictionary<string, (string Label, ulong Down, ulong Up)>();
        var dayRows = new Dictionary<DateOnly, (ulong Down, ulong Up)>();
        foreach (var fact in readout.Facts)
        {
            var local = TimeZoneInfo.ConvertTime(fact.CapturedAt, zone).DateTime;
            var day = DateOnly.FromDateTime(local);
            var dayEntry = dayRows.GetValueOrDefault(day);
            dayRows[day] = (dayEntry.Down + fact.Traffic.ReceivedBytes, dayEntry.Up + fact.Traffic.SentBytes);
            var entity = entityRows.GetValueOrDefault(fact.Label);
            entityRows[fact.Label] = (fact.Label, entity.Down + fact.Traffic.ReceivedBytes, entity.Up + fact.Traffic.SentBytes);
        }

        var csv = new System.Text.StringBuilder();
        csv.AppendLine("day,label,down_bytes,up_bytes,total_bytes");
        foreach (var (day, entry) in dayRows.OrderBy(item => item.Key)) { csv.AppendLine($"{day.ToString("yyyy-MM-dd")},DAY_TOTAL,{entry.Down},{entry.Up},{entry.Down + entry.Up}"); }
        foreach (var (label, entry) in entityRows.OrderByDescending(item => item.Value.Down + item.Value.Up)) { csv.AppendLine($"--,{CsvEscape(label)},{entry.Down},{entry.Up},{entry.Down + entry.Up}"); }
        return Results.Text(csv.ToString(), "text/csv; charset=utf-8");
    }
    catch (Exception ex)
    {
        return Results.Json(new { exists = false, error = ex.GetType().Name + ": " + ex.Message }, jsonOptions);
    }
});

static string CsvEscape(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

string AppPathFor(string app)
{
    // ETW process names carry ".exe"; Mihomo owner names usually do not. Match both forms.
    if (appPaths.TryGetValue(app, out var paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && appPaths.TryGetValue(app[..^4], out paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    if (appPaths.TryGetValue(app + ".exe", out paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    return "";
}

// ---------- tray mode: the default desktop behaviour of the published exe ----------
// `--headless` keeps the plain server behaviour (used for development and tests);
// every other launch shows the tray icon and opens the dashboard once.

var hostTask = app.RunAsync();
if (!args.Contains("--headless"))
{
    using var notifyIcon = new System.Windows.Forms.NotifyIcon
    {
        Icon = CreateTrayIcon(),
        Text = "NetScope · 网络行为分析",
        Visible = true,
    };
    var menu = new System.Windows.Forms.ContextMenuStrip();
    menu.Items.Add("打开仪表盘", null, (_, _) => OpenDashboard());
    menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
    menu.Items.Add("退出", null, (_, _) =>
    {
        notifyIcon.Visible = false;
        System.Environment.Exit(0);
    });
    notifyIcon.ContextMenuStrip = menu;
    notifyIcon.DoubleClick += (_, _) => OpenDashboard();
    OpenDashboard();
    System.Windows.Forms.Application.Run();
}
await hostTask;

static int FindFreeLoopbackPort(int preferred)
{
    for (var offset = 0; offset < 20; offset++)
    {
        var candidate = preferred + offset;
        try
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, candidate);
            probe.Start();
            probe.Stop();
            return candidate;
        }
        catch (System.Net.Sockets.SocketException)
        {
            // Port busy; try the next one.
        }
    }

    return preferred;
}

void OpenDashboard(string? address = null)
{
    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address ?? dashboardAddress) { UseShellExecute = true }); }
    catch { /* browser unavailable; nothing to do */ }
}

static System.Drawing.Icon CreateTrayIcon()
{
    var bitmap = new System.Drawing.Bitmap(32, 32);
    using var graphics = System.Drawing.Graphics.FromImage(bitmap);
    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
    using var brush = new System.Drawing.Drawing2D.LinearGradientBrush(
        new System.Drawing.Rectangle(0, 0, 32, 32), System.Drawing.Color.FromArgb(108, 140, 255), System.Drawing.Color.FromArgb(155, 108, 255), 45f);
    graphics.FillEllipse(brush, 2, 2, 28, 28);
    using var font = new System.Drawing.Font("Segoe UI", 15, System.Drawing.FontStyle.Bold);
    using var textBrush = new System.Drawing.SolidBrush(System.Drawing.Color.White);
    var size = graphics.MeasureString("N", font);
    graphics.DrawString("N", font, textBrush, (32 - size.Width) / 2, (32 - size.Height) / 2 - 1);
    var handle = bitmap.GetHicon();
    return System.Drawing.Icon.FromHandle(handle);
}

record ConnectionRow(Guid Id, string Host, string App, string Network, string Route, ulong Down, ulong Up, DateTimeOffset Started, string Rule);
record LiveStats(string State, string Version, int ErrorCode, ulong Down, ulong Up, ulong SessionDown, ulong SessionUp, double SpeedDown, double SpeedUp,
    double[] SpeedSamples, HostStat[] Hosts, RouteStat[] Routes, ConnectionRow[] Connections,
    string CaptureState, AppStat[] Apps, int Active, RuleStat[] Rules,
    ulong ConnsMatched, ulong ConnsBlocked, ulong ConnsFailed, DirectStat[] Direct);
record HostStat(string Host, ulong Down, ulong Up, uint Count);
record RouteStat(string Route, ulong Down, ulong Up, uint Count);
record AppStat(string App, ulong Bytes, string[] Paths);
record RuleStat(string Label, ulong Down, ulong Up, uint Count);
record DirectStat(string App, string Remote, ulong Bytes, DirectPath Path);




enum ControllerSetting { Controller, Secret, Port }
