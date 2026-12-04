using FlowLedger.Application.History;
using FlowLedger.Application.Monitoring;
using FlowLedger.Domain.Accounting;

namespace FlowLedger.Web;

/// <summary>Records cumulative stream snapshots so the history store can calculate interval deltas.</summary>
public sealed class HistoryRecorder(IHistoryStore store)
{
    private const int MaxNamedEntries = 8191;
    private readonly object gate = new();
    private readonly SemaphoreSlim flushGate = new(1, 1);
    private readonly Guid proxyEpoch = Guid.NewGuid();
    private readonly Dictionary<string, (HistoryLayer Layer, Dictionary<string, HistoryEntry> Entries)> proxyTotals = [];
    private readonly HashSet<string> changedStreams = [];
    private readonly Dictionary<(string Stream, Guid Epoch), (long Sequence, DateTimeOffset Start)> sequences = [];
    private ApplicationTrafficSnapshot? applications;
    private IReadOnlyList<HistoryFrame> inFlight = [];
    private bool initialized;

    public void Add(string stream, HistoryLayer layer, string key, string label, TrafficVolume delta)
    {
        if (delta == default) { return; }
        lock (gate)
        {
            if (!proxyTotals.TryGetValue(stream, out var total))
            {
                total = (layer, []);
                proxyTotals.Add(stream, total);
            }

            if (total.Entries.Count >= MaxNamedEntries && !total.Entries.ContainsKey(key))
            {
                key = label = "$unknown";
            }

            var previous = total.Entries.GetValueOrDefault(key)?.Total ?? default;
            total.Entries[key] = new HistoryEntry(key, label, previous.Add(delta));
            changedStreams.Add(stream);
        }
    }

    public void ObserveApplications(ApplicationTrafficSnapshot snapshot)
    {
        if (snapshot.Ledger.Observed is null) { return; }
        lock (gate)
        {
            applications = snapshot;
        }
    }

    public async Task FlushAsync()
    {
        await flushGate.WaitAsync();
        try
        {
            if (inFlight.Count == 0) { inFlight = TakeFrames(); }
            if (inFlight.Count == 0) { return; }

            await Task.Run(() =>
            {
                if (!initialized)
                {
                    store.Initialize();
                    initialized = true;
                }

                store.Append(inFlight);
            });
            inFlight = [];
        }
        finally { flushGate.Release(); }
    }

    private IReadOnlyList<HistoryFrame> TakeFrames()
    {
        lock (gate)
        {
            var capturedAt = DateTimeOffset.UtcNow;
            var frames = new List<HistoryFrame>();
            foreach (var stream in changedStreams)
            {
                var (layer, entries) = proxyTotals[stream];
                var cumulative = entries.Values.ToArray();
                var observed = cumulative.Aggregate(default(TrafficVolume), (sum, item) => sum.Add(item.Total));
                frames.Add(Frame(stream, layer, proxyEpoch, capturedAt, observed, cumulative, ""));
            }

            if (applications is { } snapshot && snapshot.Ledger.Observed is { } applicationTotal)
            {
                var entries = snapshot.Ledger.Processes.Select(process => new HistoryEntry(
                    $"{process.ProcessId}:{process.FirstSeenQpc}", process.Name, process.Traffic.Total)).ToList();
                entries.Add(new HistoryEntry("$unknown", "$unknown", snapshot.Ledger.Unidentified.Total));
                var quality = snapshot.State is not (ApplicationCaptureState.Running or ApplicationCaptureState.Stopped)
                    || !snapshot.LossCounterAvailable || snapshot.Ledger.IdentityUncertain || snapshot.Ledger.CapacityReached
                    || snapshot.Ledger.RejectedEvents > 0 ? "PartialCapture" : "";
                frames.Add(Frame("applications", HistoryLayer.Application, snapshot.Epoch, capturedAt, applicationTotal.Total, entries, quality));
            }

            changedStreams.Clear();
            applications = null;
            return frames;
        }
    }

    private HistoryFrame Frame(string stream, HistoryLayer layer, Guid epoch, DateTimeOffset capturedAt,
        TrafficVolume observed, IReadOnlyList<HistoryEntry> entries, string quality)
    {
        var key = (stream, epoch);
        var previous = sequences.GetValueOrDefault(key, (0, capturedAt));
        var sequence = previous.Sequence + 1;
        sequences[key] = (sequence, previous.Start);
        return new HistoryFrame(Guid.NewGuid(), epoch, stream, layer, sequence, previous.Start, capturedAt, observed, entries, quality);
    }
}
