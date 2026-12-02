using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;

namespace FlowLedger.Web;

/// <summary>
/// Streams the mihomo log endpoint to count connection outcomes the connections API
/// cannot express: rejected by rule (REJECT) and outbound dial failures. Only keyword
/// evidence from the core itself is counted; nothing is inferred.
/// </summary>
public sealed class MihomoLogMonitor : IAsyncDisposable
{
    private CancellationTokenSource? lifetime = new();
    private Task? loop;
    private readonly SemaphoreSlim gate = new(1, 1);
    private (string Controller, string Secret) config;

    public ulong Matched { get; private set; }
    public ulong Blocked { get; private set; }
    public ulong DialFailed { get; private set; }
    private readonly object dataGate = new();
    private readonly Dictionary<string, (uint Blocked, uint Failed)> perHost = [];
    private static readonly Regex TargetRegex = new(@"-->\s*([^\s]+):(\d+)", RegexOptions.Compiled);

    public (ulong Matched, ulong Blocked, ulong DialFailed, IReadOnlyList<(string Host, uint Blocked, uint Failed)> Top) Snapshot()
    {
        lock (dataGate)
        {
            var top = perHost.OrderByDescending(item => item.Value.Blocked + item.Value.Failed).Take(10)
                .Select(item => (item.Key, item.Value.Blocked, item.Value.Failed)).ToList();
            return (Matched, Blocked, DialFailed, top);
        }
    }

    public void Restart(string controller, string secret)
    {
        config = (controller.TrimEnd('/'), secret);
        Stop();
        lifetime = new CancellationTokenSource();
        loop = Task.Run(() => RunAsync(lifetime!.Token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        var backoff = TimeSpan.FromSeconds(3);
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                socket.Options.SetRequestHeader("Authorization", $"Bearer {config.Secret}");
                await socket.ConnectAsync(new Uri($"{config.Controller.Replace("http", "ws")}/logs?level=info"), token);
                var buffer = new byte[16384];
                while (!token.IsCancellationRequested && socket.State == WebSocketState.Open)
                {
                    var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                    if (received.Count == 0) { break; }
                    Handle(Encoding.UTF8.GetString(buffer, 0, received.Count));
                }
            }
            catch (OperationCanceledException) { break; }
            catch { /* reconnect after backoff */ }

            try { await Task.Delay(backoff, token); } catch (OperationCanceledException) { break; }
        }
    }

    private void Handle(string raw)
    {
        string payload;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            payload = document.RootElement.TryGetProperty("payload", out var value) ? value.GetString() ?? "" : "";
        }
        catch { return; }

        if (payload.Length == 0) { return; }
        var host = TargetRegex.Match(payload) is { Success: true } match ? match.Groups[1].Value : "";
        lock (dataGate)
        {
            if (payload.Contains(" match ", StringComparison.Ordinal))
            {
                Matched++;
                if (payload.Contains("REJECT", StringComparison.Ordinal))
                {
                    Blocked++;
                    if (host.Length > 0) { Record(host, blocked: true); }
                }
            }
            else if (payload.Contains("dial", StringComparison.OrdinalIgnoreCase) &&
                     payload.Contains('e') &&
                     (payload.Contains("error", StringComparison.OrdinalIgnoreCase) || payload.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
                      payload.Contains("refused", StringComparison.OrdinalIgnoreCase) || payload.Contains("unreachable", StringComparison.OrdinalIgnoreCase) ||
                      payload.Contains("reset", StringComparison.OrdinalIgnoreCase)))
            {
                DialFailed++;
                if (host.Length > 0) { Record(host, blocked: false); }
            }
        }
    }

    private void Record(string host, bool blocked)
    {
        var entry = perHost.GetValueOrDefault(host);
        perHost[host] = blocked ? (entry.Blocked + 1, entry.Failed) : (entry.Blocked, entry.Failed + 1);
    }

    public async ValueTask DisposeAsync()
    {
        Stop();
        await Task.CompletedTask;
    }

    private void Stop()
    {
        lifetime?.Cancel();
        try { loop?.Wait(TimeSpan.FromSeconds(2)); } catch { /* aggregate of cancelled loop */ }
        lifetime?.Dispose();
        lifetime = null;
        loop = null;
    }
}

