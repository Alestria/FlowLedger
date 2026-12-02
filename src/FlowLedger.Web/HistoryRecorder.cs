using FlowLedger.Application.History;
using FlowLedger.Domain.Accounting;

namespace FlowLedger.Web;

/// <summary>
/// Buffers per-poll entity deltas (hosts, routes, applications) and flushes them as
/// bounded observation frames to the local SQLite ledger. Missing polls stay missing:
/// only observed deltas are written, never backfilled zeros.
/// </summary>
public sealed class HistoryRecorder(IHistoryStore store)
{
    private readonly object gate = new();
    private readonly Dictionary<string, HistoryLayer> layers = [];
    private readonly Dictionary<string, Dictionary<string, (string Label, TrafficVolume Traffic)>> pending = [];
    private readonly Dictionary<string, (Guid Epoch, long Sequence, DateTimeOffset Start)> meta = [];
    private IHistoryStore? initialized;

    public void Add(string stream, HistoryLayer layer, string key, string label, TrafficVolume delta)
    {
        if (delta.ReceivedBytes == 0 && delta.SentBytes == 0) { return; }
        lock (gate)
        {
            layers[stream] = layer;
            var bucket = pending.GetValueOrDefault(stream);
            if (bucket is null) { pending[stream] = bucket = []; }
            var previous = bucket.GetValueOrDefault(key);
            bucket[key] = (label, previous.Traffic.Add(delta));
        }
    }

    public void AddTotal(string stream, HistoryLayer layer, IReadOnlyList<(string Key, string Label, TrafficVolume Cumulative)> current)
    {
        lock (gate)
        {
            layers[stream] = layer;
            var bucket = pending.GetValueOrDefault(stream);
            if (bucket is null) { pending[stream] = bucket = []; }
            foreach (var (key, label, cumulative) in current)
            {
                var previousTotal = cumulativeTotals.GetValueOrDefault((stream, key));
                if (cumulative.ReceivedBytes < previousTotal.ReceivedBytes || cumulative.SentBytes < previousTotal.SentBytes) { continue; }
                var delta = new TrafficVolume(cumulative.ReceivedBytes - previousTotal.ReceivedBytes, cumulative.SentBytes - previousTotal.SentBytes);
                cumulativeTotals[(stream, key)] = cumulative;
                var previous = bucket.GetValueOrDefault(key);
                bucket[key] = (label, previous.Traffic.Add(delta));
            }
        }
    }

    private readonly Dictionary<(string Stream, string Key), TrafficVolume> cumulativeTotals = [];

    public async Task FlushAsync()
    {
        List<HistoryFrame> frames;
        lock (gate)
        {
            frames = [];
            foreach (var (stream, bucket) in pending)
            {
                if (bucket.Count == 0) { continue; }
                var layer = layers.GetValueOrDefault(stream, HistoryLayer.Domain);
                var metaEntry = meta.GetValueOrDefault(stream);
                var epoch = metaEntry.Epoch == default ? Guid.NewGuid() : metaEntry.Epoch;
                var sequence = metaEntry.Sequence + 1;
                var start = metaEntry.Start == default ? DateTimeOffset.UtcNow : metaEntry.Start;
                meta[stream] = (epoch, sequence, start);
                var entries = bucket.Select(item => new HistoryEntry(item.Key, item.Value.Label, item.Value.Traffic)).ToArray();
                var total = new TrafficVolume(entries.Aggregate(0UL, (sum, item) => sum + item.Total.ReceivedBytes), entries.Aggregate(0UL, (sum, item) => sum + item.Total.SentBytes));
                frames.Add(new(Guid.NewGuid(), epoch, stream, layer, sequence, start, DateTimeOffset.UtcNow, total, entries, ""));
                bucket.Clear();
            }
        }

        if (frames.Count == 0) { return; }
        var store = initialized ??= EnsureInitialized();
        await Task.Run(() => store.Append(frames));
    }

    private IHistoryStore EnsureInitialized()
    {
        store.Initialize();
        return store;
    }
}
