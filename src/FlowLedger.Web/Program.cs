using System.Diagnostics;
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

const string DashboardAddress = "http://127.0.0.1:8940";
if (OperatingSystem.IsWindows() && !args.Contains("--headless"))
{
    await DesktopLauncher.RunAsync(new Uri(DashboardAddress));
    return;
}

// Self-elevation: the Mihomo listener rows and the ETW layer are only fully visible
// to an elevated process, so a non-elevated launch relaunches itself once with runas.
// Declining the UAC prompt falls through to degraded Clash-only operation.
if (OperatingSystem.IsWindows() && !args.Contains("--elevated"))
{
    using var currentIdentity = System.Security.Principal.WindowsIdentity.GetCurrent();
    var currentIsAdmin = new System.Security.Principal.WindowsPrincipal(currentIdentity)
        .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    if (!currentIsAdmin && Environment.ProcessPath is { } exePath)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath)
            {
                Arguments = "--headless --elevated",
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

const string DesktopSessionPrefix = "--desktop-session=";
var desktopSession = args.FirstOrDefault(argument => argument.StartsWith(DesktopSessionPrefix, StringComparison.Ordinal));
using var desktopWorker = desktopSession is null ? null : DesktopWorker.Connect(desktopSession[DesktopSessionPrefix.Length..]);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
// Content/Web roots are pinned to the executable directory above so any launcher CWD works.
builder.WebHost.UseUrls(DashboardAddress);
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
await using IApplicationTrafficSource? appSource = OperatingSystem.IsWindows() ? new WindowsApplicationTrafficSource() : null;
var processElevated = OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent())
    .IsInRole(WindowsBuiltInRole.Administrator);
DnsResolutionCache? dnsCache = null;
using var dnsMonitor = appSource?.Read().State == ApplicationCaptureState.Running ? new DnsClientMonitor(Guid.NewGuid()) : null;
if (dnsMonitor is not null)
{
    Console.WriteLine("ETW application capture running.");
    try
    {
        dnsCache = new DnsResolutionCache();
        dnsMonitor.OnObserved += (domain, address) => dnsCache.Observe(domain, address, System.Diagnostics.Stopwatch.GetTimestamp());
        dnsMonitor.Start();
        Console.WriteLine("DNS observation running.");
    }
    catch { /* DNS layer is optional; direct endpoints stay IP-labelled */ }
}

var recorder = new HistoryRecorder(new SqliteHistoryStore(SqliteHistoryStore.DefaultPath));
var eventStore = new ConnectionEventStore(ConnectionEventStore.DefaultPath);
await using var logMonitor = new MihomoLogMonitor();
logMonitor.Restart(controller, secret);

var connectionTotals = new Dictionary<Guid, (DateTimeOffset Started, ulong Down, ulong Up)>();
var eventRecorded = new Dictionary<Guid, (ulong Down, ulong Up, string Host, string App, string Route, string Rule)>();
var seenConnectionIds = new HashSet<Guid>();
var hostTotals = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
var routeTotals = new Dictionary<string, (ulong Down, ulong Up, uint Count)>();
var ruleTotals = new Dictionary<string, (string Rule, string Payload, ulong Down, ulong Up, uint Count)>();
var appPaths = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
AppStat[] windowsApps = [];
DirectStat[] windowsEndpoints = [];
ulong sessionDown = 0;
ulong sessionUp = 0;
long lastSampleTicks = 0;
string proxyVersion = "";
var speedSamples = new Queue<double>();
double speedDown = 0;
double speedUp = 0;
LiveStats? latest = null;
Guid proxyEpoch = Guid.Empty;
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
    hostTotals.Clear();
    routeTotals.Clear();
    ruleTotals.Clear();
    sessionDown = sessionUp = 0;
    speedDown = speedUp = 0;
    lastSampleTicks = 0;
    speedSamples.Clear();
    proxyEpoch = Guid.Empty;
    latest = null;
}

async Task PollOnceAsync(CancellationToken stopping)
{
    SampleWindowsTraffic();
    proxySource ??= new ClashProxySource(controller, secret, proxyPort);
    var readout = await proxySource.ReadAsync(stopping);
    var nowTicks = Stopwatch.GetTimestamp();
    proxyReadState = readout.State;
    proxyState = readout.State.ToString();
    proxyErrorCode = readout.ErrorCode;
    if (readout.State != ProxyReadState.Available || readout.Observation is not { } observation)
    {
        latest = new LiveStats(proxyState, proxyVersion, proxyErrorCode, 0, 0, sessionDown, sessionUp, speedDown, speedUp,
            speedSamples.ToArray(), [], [], [], captureState, windowsApps, 0, [],
            logMonitor.Snapshot().Matched, logMonitor.Snapshot().Blocked, logMonitor.Snapshot().DialFailed, windowsEndpoints);
        return;
    }

    if (proxyEpoch != Guid.Empty && proxyEpoch != observation.CoreEpoch)
    {
        ResetSession();
    }
    proxyEpoch = observation.CoreEpoch;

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
        var downDelta = lastSampleTicks != 0 && connection.Total.ReceivedBytes >= previous.Down
            ? connection.Total.ReceivedBytes - previous.Down : 0;
        var upDelta = lastSampleTicks != 0 && connection.Total.SentBytes >= previous.Up
            ? connection.Total.SentBytes - previous.Up : 0;
        connectionTotals[connection.Id] = (connection.Started, connection.Total.ReceivedBytes, connection.Total.SentBytes);
        downDeltaSum += downDelta;
        upDeltaSum += upDelta;
        // 次数语义 = 新建连接（mihomo 接受并发起转发的连接），不是字节增量事件。
        var isNewConnection = seenConnectionIds.Add(connection.Id);
        var connectionCount = isNewConnection ? 1u : 0u;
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

    latest = new LiveStats(proxyState, proxyVersion, proxyErrorCode, nowDown, nowUp, sessionDown, sessionUp, speedDown, speedUp,
        speedSamples.ToArray(),
        hostTotals.OrderByDescending(item => item.Value.Down + item.Value.Up).Take(12)
            .Select(item => new HostStat(item.Key, item.Value.Down, item.Value.Up, item.Value.Count)).ToArray(),
        routeTotals.OrderByDescending(item => item.Value.Down + item.Value.Up).Take(8)
            .Select(item => new RouteStat(item.Key, item.Value.Down, item.Value.Up, item.Value.Count)).ToArray(),
        rows.OrderByDescending(row => row.Down + row.Up).ToArray(),
        captureState, windowsApps,
        observation.Connections.Count,
        ruleTotals.Values.OrderByDescending(item => item.Down + item.Up).Take(12)
            .Select(item => new RuleStat($"{item.Rule} · {item.Payload}", item.Down, item.Up, item.Count)).ToArray(),
        logMonitor.Snapshot().Matched, logMonitor.Snapshot().Blocked, logMonitor.Snapshot().DialFailed, windowsEndpoints);
}

void SampleWindowsTraffic()
{
    if (appSource is null) { return; }
    var snapshot = appSource.Read();
    captureState = snapshot.State.ToString();
    recorder.ObserveApplications(snapshot);

    // ETW snapshots already contain cumulative bytes. Build each display rollup from this sample.
    var processes = snapshot.Ledger.Processes;
    var byPid = processes.GroupBy(process => process.ProcessId).Where(group => group.Count() == 1)
        .ToDictionary(group => group.Key, group => group.Single());

    string RootName(ProcessTraffic process)
    {
        var root = process;
        while (byPid.TryGetValue(root.ParentPid, out var parent) && parent.FirstSeenQpc < root.FirstSeenQpc)
        {
            root = parent;
        }

        return root.Name;
    }

    var totals = new Dictionary<string, TrafficVolume>(StringComparer.OrdinalIgnoreCase);
    appPaths.Clear();
    foreach (var process in processes)
    {
        var group = RootName(process);
        totals[group] = totals.GetValueOrDefault(group).Add(process.Traffic.Total);
        if (process.ExecutablePath is { Length: > 0 } path)
        {
            if (!appPaths.TryGetValue(process.Name, out var paths))
            {
                appPaths[process.Name] = paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            paths.Add(path);
        }
    }

    windowsApps = totals
        .Select(item => new AppStat(item.Key, item.Value.ReceivedBytes + item.Value.SentBytes,
            appPaths.GetValueOrDefault(item.Key)?.Order(StringComparer.OrdinalIgnoreCase).ToArray() ?? []))
        .OrderByDescending(item => item.Bytes).Take(12).ToArray();

    var endpoints = new Dictionary<(string App, string Display, DirectPath Path), TrafficVolume>();
    foreach (var endpoint in snapshot.Direct?.Endpoints ?? [])
    {
        var remote = endpoint.Remote;
        var colon = remote.LastIndexOf(':');
        var address = colon > 0 ? remote[..colon] : remote;
        var port = colon > 0 ? remote[(colon + 1)..] : "";
        // DNS evidence changes only the label. It never adds a second copy of these bytes.
        var domain = dnsCache?.Resolve(address) ?? "";
        var display = domain.Length > 0 ? $"{domain}:{port}" : remote;
        var key = (endpoint.App, display, InferDirectPath(endpoint.App, port));
        endpoints[key] = endpoints.GetValueOrDefault(key).Add(endpoint.Traffic);
    }

    windowsEndpoints = endpoints.Select(item => new DirectStat(item.Key.App, item.Key.Display,
        item.Value.ReceivedBytes + item.Value.SentBytes, item.Key.Path))
        .OrderByDescending(item => item.Bytes).Take(12).ToArray();
}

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
    var core = ClashProxySource.TryEndpoint(controller, out var endpoint) ? owners.Controller(endpoint!.Port) : null;
    var report = DataQualityAssessor.Assess(new DataQualityInput(
        processElevated,
        appSource?.Read(),
        proxyReadState,
        proxyVersion,
        proxyErrorCode,
        controller,
        core?.ProcessId,
        owners.Controller(proxyPort)?.ProcessId,
        latest?.Active ?? 0,
        dnsCache is not null,
        dnsCache?.Count ?? 0,
        CanOpenReadWrite(SqliteHistoryStore.DefaultPath),
        CanOpenReadWrite(ConnectionEventStore.DefaultPath)));
    return Results.Json(report, jsonOptions);
});

app.MapGet("/api/config", async (HttpContext context) =>
{
    await gate.WaitAsync(context.RequestAborted);
    try { return Results.Json(new { controller, port = proxyPort, hasSecret = secret.Length > 0 }, jsonOptions); }
    finally { gate.Release(); }
});

app.MapPost("/api/config", async (HttpContext context) =>
{
    if (!context.Request.HasJsonContentType())
    {
        return Results.BadRequest(new { error = "设置请求必须使用 JSON。" });
    }

    JsonDocument payload;
    try { payload = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted); }
    catch (JsonException) { return Results.BadRequest(new { error = "设置 JSON 格式无效。" }); }
    using var document = payload;
    var fields = document.RootElement;
    if (fields.ValueKind != JsonValueKind.Object)
    {
        return Results.BadRequest(new { error = "设置必须为 JSON 对象。" });
    }

    string? requestedController = null;
    if (fields.TryGetProperty("controller", out var controllerField))
    {
        if (controllerField.ValueKind != JsonValueKind.String ||
            !ClashProxySource.TryEndpoint(controllerField.GetString()!.Trim(), out var uri))
        {
            return Results.BadRequest(new { error = "控制器须为本机 HTTP(S) 地址，例如 http://127.0.0.1:9097。" });
        }
        requestedController = uri!.GetLeftPart(UriPartial.Authority);
    }

    string? requestedSecret = null;
    if (fields.TryGetProperty("secret", out var secretField))
    {
        if (secretField.ValueKind != JsonValueKind.String ||
            secretField.GetString() is not { Length: <= 4096 } value || value.Any(char.IsControl))
        {
            return Results.BadRequest(new { error = "密钥不能包含换行或控制字符，且最多 4096 个字符。" });
        }
        requestedSecret = value;
    }

    int? requestedPort = null;
    if (fields.TryGetProperty("port", out var portField))
    {
        if (portField.ValueKind != JsonValueKind.Number || !portField.TryGetInt32(out var port) || port is < 1 or > 65535)
        {
            return Results.BadRequest(new { error = "混合端口须为 1 至 65535 之间的整数。" });
        }
        requestedPort = port;
    }

    await gate.WaitAsync(context.RequestAborted);
    try
    {
        var newController = requestedController ?? controller;
        var newSecret = requestedSecret ?? secret;
        var newPort = requestedPort ?? proxyPort;
        if (newController == controller && newSecret == secret && newPort == proxyPort)
        {
            return Results.Json(new { ok = true }, jsonOptions);
        }

        var tempPath = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(
                new { controller = newController, secret = newSecret, port = newPort }, jsonOptions));
            File.Move(tempPath, configPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tempPath); }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException) { }
            return Results.Json(new { error = "无法写入本机设置，现有连接设置仍有效。" }, statusCode: 500);
        }

        if (proxySource is not null) { await proxySource.DisposeAsync(); proxySource = null; }
        controller = newController; secret = newSecret; proxyPort = newPort;
        logMonitor.Restart(controller, secret);
        ResetSession();
        proxyState = "Unavailable";
        proxyReadState = ProxyReadState.Unavailable;
        proxyVersion = "";
        proxyErrorCode = 0;
        return Results.Json(new { ok = true }, jsonOptions);
    }
    finally { gate.Release(); }
});

app.MapGet("/api/drill/domain", async (string name) =>
{
    var (apps, recent, down, up, count) = await eventStore.QueryDomainAsync(name);
    return Results.Json(new { name, count, down, up, apps, recent }, jsonOptions);
});

app.MapGet("/api/overview", async (int minutes, int bucket = 0) =>
{
    var now = DateTimeOffset.Now;
    var todayStart = new DateTimeOffset(now.Date, TimeZoneInfo.Local.GetUtcOffset(now.Date));
    var sinceForRange = minutes switch
    {
        15 => now.AddMinutes(-15),
        60 => now.AddHours(-1),
        360 => now.AddHours(-6),
        _ => todayStart,
    };
    var bucketSeconds = bucket is >= 15 and <= 3600 ? bucket : minutes switch
    {
        15 => 60,
        60 => 300,
        360 => 1800,
        _ => 3600,
    };
    var observed = await eventStore.ReadSinceAsync(sinceForRange < todayStart ? sinceForRange : todayStart);
    var fromUnix = sinceForRange.ToUnixTimeSeconds();
    var todayUnix = todayStart.ToUnixTimeSeconds();
    var toUnix = now.ToUnixTimeSeconds();
    var rows = observed.Where(row => row.Unix >= todayUnix && row.Unix <= toUnix).ToArray();
    var inRange = observed.Where(row => row.Unix >= fromUnix && row.Unix <= toUnix).ToArray();

    uint conns = (uint)rows.Length;
    ulong traffic = rows.Aggregate(0UL, (sum, row) => sum + row.Down + row.Up);
    uint domains = (uint)rows.Select(row => row.Host).Distinct().Count();
    uint apps = (uint)rows.Select(row => row.App).Distinct().Count();

    var appRank = rows.GroupBy(row => row.App)
        .Select(group => new { name = group.Key, down = group.Aggregate(0UL, (s, r) => s + r.Down), up = group.Aggregate(0UL, (s, r) => s + r.Up), count = (uint)group.Count() })
        .OrderByDescending(item => item.down + item.up).ThenBy(item => item.name, StringComparer.OrdinalIgnoreCase).Take(15).ToArray();
    var domainStats = rows.GroupBy(row => row.Host)
        .Select(group => new { name = group.Key, down = group.Aggregate(0UL, (s, r) => s + r.Down), up = group.Aggregate(0UL, (s, r) => s + r.Up), count = (uint)group.Count() })
        .ToArray();
    var domainRank = domainStats.OrderByDescending(item => item.down + item.up)
        .ThenBy(item => item.name, StringComparer.OrdinalIgnoreCase).Take(12).ToArray();
    var domainsByCount = domainStats.OrderByDescending(item => item.count).ThenByDescending(item => item.down + item.up)
        .ThenBy(item => item.name, StringComparer.OrdinalIgnoreCase).Take(12).ToArray();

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
        .Select(item => new { item.unix, label = DateTimeOffset.FromUnixTimeSeconds(item.unix).ToLocalTime().ToString("HH:mm"), item.down, item.up })
        .ToArray();

    return Results.Json(new
    {
        today = new { conns, traffic, domains, apps },
        apps = appRank,
        domains = domainRank,
        domainsByCount,
        ratio,
        trend,
        bucketSeconds,
        fromUnix,
        toUnix,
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

static string CsvEscape(string value)
{
    var trimmed = value.TrimStart(' ');
    if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n') { value = "'" + value; }
    return "\"" + value.Replace("\"", "\"\"") + "\"";
}

string AppPathFor(string app)
{
    // ETW process names carry ".exe"; Mihomo owner names usually do not. Match both forms.
    if (appPaths.TryGetValue(app, out var paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && appPaths.TryGetValue(app[..^4], out paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    if (appPaths.TryGetValue(app + ".exe", out paths)) { return paths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).FirstOrDefault() ?? ""; }
    return "";
}

Task[] background = [];
try
{
    await app.StartAsync();
    var stopping = app.Lifetime.ApplicationStopping;
    background =
    [
        RunLoopAsync(async () =>
        {
            await gate.WaitAsync(stopping);
            try { await PollOnceAsync(stopping); }
            finally { gate.Release(); }
        }, TimeSpan.FromSeconds(2), stopping),
        RunLoopAsync(recorder.FlushAsync, TimeSpan.FromSeconds(15), stopping),
        RunLoopAsync(eventStore.PruneAsync, TimeSpan.FromHours(6), stopping),
    ];
    desktopWorker?.OnStarted(app.Lifetime);
    await app.WaitForShutdownAsync();
}
finally
{
    app.Lifetime.StopApplication();
    await Task.WhenAll(background);
    try { await recorder.FlushAsync(); }
    catch (Exception ex) { Trace.TraceError("FlowLedger final history write failed: {0}", ex.GetType().Name); }
    if (proxySource is not null) { await proxySource.DisposeAsync(); }
    await app.DisposeAsync();
}

static Task RunLoopAsync(Func<Task> sample, TimeSpan interval, CancellationToken stopping) => Task.Run(async () =>
{
    try
    {
        while (!stopping.IsCancellationRequested)
        {
            try { await sample(); }
            catch (Exception)
            {
                if (stopping.IsCancellationRequested) { return; }
                // A transient error is retried on the next tick.
            }
            await Task.Delay(interval, stopping);
        }
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
});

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
