using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace FlowLedger.Infrastructure.Windows.Monitoring;

/// <summary>
/// Lightweight Windows DNS observation: a second ETW session on the DNS-Client
/// manifest provider, parsing QueryCompleted (3008) events into domain→IP evidence.
/// Failures degrade silently; no DNS event means no cache entries, never guessed ones.
/// </summary>
internal sealed class DnsClientMonitor(Guid epoch) : IDisposable
{
    private const string ProviderName = "Microsoft-Windows-DNS-Client";
    private static readonly Guid DnsClientGuid = new("1c95126e-7eef-4adf-9218-1e5f1e9dbf36");
    private static readonly int QueryCompleted = 3008;

    private readonly SemaphoreSlim gate = new(1, 1);
    private TraceEventSession? session;
    private Task? consumer;
    private bool disposed;

    public void Start()
    {
        try
        {
            var name = $"FlowLedgerDns-{epoch:N}";
            session = new TraceEventSession(name, TraceEventSessionOptions.NoRestartOnCreate)
            {
                BufferSizeMB = 16,
                StopOnDispose = true,
            };
            session.EnableProvider(DnsClientGuid, TraceEventLevel.Informational);
            var source = new ETWTraceEventSource(name);
            var parser = new DynamicTraceEventParser(source);
            parser.All += OnDnsEvent;
            consumer = Task.Factory.StartNew(() =>
            {
                try { source.Process(); }
                catch { /* session stopped */ }
            }, TaskCreationOptions.LongRunning);
        }
        catch
        {
            session?.Dispose();
            session = null;
        }
    }

    private void OnDnsEvent(TraceEvent data)
    {
        if ((int)data.ID != QueryCompleted || data.EventName.Contains("QueryStart", StringComparison.OrdinalIgnoreCase)) { return; }
        try
        {
            var queryName = data.PayloadByName("QueryName")?.ToString() ?? "";
            var queryResults = data.PayloadByName("QueryResults")?.ToString() ?? "";
            if (queryName.Length == 0 || queryResults.Length == 0) { return; }

            foreach (var part in queryResults.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var address = part.Trim();
                if (address.Length == 0) { continue; }
                var cut = address.IndexOf(':');
                if (cut > 0) { address = address[..cut]; }
                OnObserved?.Invoke(queryName.Trim(), address);
            }
        }
        catch
        {
            // Malformed DNS event: skip, never emit a partial mapping.
        }
    }

    internal event Action<string, string>? OnObserved;

    public void Dispose()
    {
        if (disposed) { return; }
        disposed = true;
        try
        {
            session?.Stop();
            consumer?.Wait(TimeSpan.FromSeconds(2));
            session?.Dispose();
        }
        catch { /* best effort */ }
    }
}