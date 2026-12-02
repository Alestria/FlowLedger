using System.Net;

namespace FlowLedger.Domain.Network;

/// <summary>
/// IP → domain cache fed by observed DNS query results. Entries carry an expiry so a
/// stale mapping never names a connection that resolves elsewhere. Domains are only
/// ever attached from evidence, never inferred from an address.
/// </summary>
public sealed class DnsResolutionCache(int maximumEntries = 4096, TimeSpan ttl = default)
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);
    private readonly object gate = new();
    private readonly Dictionary<string, (string Domain, long ExpiresQpc)> entries = [];
    private readonly Queue<string> order = [];
    private readonly TimeSpan entryTtl = ttl == default ? DefaultTtl : ttl;

    public void Observe(string domain, string address, long nowQpc)
    {
        if (string.IsNullOrWhiteSpace(domain) || !IPAddress.TryParse(address, out _)) { return; }
        lock (gate)
        {
            if (entries.Count >= maximumEntries && !entries.ContainsKey(address))
            {
                // Evict the oldest insertion to stay bounded.
                while (order.Count > 0 && entries.Count >= maximumEntries)
                {
                    var oldest = order.Dequeue();
                    entries.Remove(oldest);
                }
            }

            if (!entries.ContainsKey(address)) { order.Enqueue(address); }
            var ttlQpc = (long)(entryTtl.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            entries[address] = (domain, nowQpc + ttlQpc);
        }
    }

    public string? Resolve(string address)
    {
        if (!IPAddress.TryParse(address, out _)) { return null; }
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (entries.TryGetValue(address, out var entry) && entry.ExpiresQpc > now) { return entry.Domain; }
            entries.Remove(address);
            return null;
        }
    }

    public int Count
    {
        get { lock (gate) { return entries.Count; } }
    }

    public IReadOnlyDictionary<string, string> Snapshot(long nowQpc)
    {
        var result = new Dictionary<string, string>();
        lock (gate)
        {
            foreach (var (address, entry) in entries)
            {
                if (entry.ExpiresQpc > nowQpc) { result[address] = entry.Domain; }
            }
        }

        return result;
    }
}