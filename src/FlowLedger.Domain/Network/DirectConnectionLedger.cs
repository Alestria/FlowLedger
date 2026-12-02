using FlowLedger.Domain.Accounting;

namespace FlowLedger.Domain.Network;

public enum DirectPath { Direct, OtherProxy, Unknown }

/// <summary>One observed non-loopback endpoint reached by an application.</summary>
public sealed record DirectEndpoint(string App, string Remote, DirectPath Path, TrafficVolume Traffic);

public sealed record DirectConnectionSnapshot(DirectEndpoint[] Endpoints, ulong Events, bool CapacityReached);

/// <summary>
/// Windows-global observation layer: aggregates ETW TCP/UDP send/recv events per
/// (application, remote endpoint). Loopback destinations are excluded so traffic that
/// only reaches a local proxy is not double-counted here; those connections belong to
/// the proxy layer. Endpoint is remote IP:port; domains are attached later from DNS or
/// proxy metadata, never guessed from an IP.
/// </summary>
public sealed class DirectConnectionLedger(int maximumEndpoints = 4096)
{
    private readonly record struct Key(string App, string Remote);
    private readonly Dictionary<Key, TrafficVolume> rows = [];
    private TrafficVolume observed;
    private ulong events;
    private bool capacity;

    public void Observe(string app, string remote, DirectPath path, TrafficVolume delta)
    {
        if (delta.ReceivedBytes == 0 && delta.SentBytes == 0) { return; }
        events++;
        var key = new Key(app, remote);
        if (!rows.ContainsKey(key) && rows.Count >= maximumEndpoints)
        {
            capacity = true;
            return;
        }

        observed = observed.Add(delta);
        rows[key] = rows.GetValueOrDefault(key).Add(delta);
    }

    public DirectConnectionSnapshot Snapshot() => new(
        rows.Select(item => new DirectEndpoint(item.Key.App, item.Key.Remote, DirectPath.Unknown, item.Value)).OrderByDescending(item => item.Traffic.ReceivedBytes + item.Traffic.SentBytes).ToArray(),
        events, capacity);
}