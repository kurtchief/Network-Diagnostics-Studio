using Nds.Core;

namespace Nds.Storage;

/// <summary>Persists telemetry before analysis and restores open incident state after a process restart.</summary>
public sealed class IncidentStoreCoordinator(IEventStore store, IncidentCorrelator correlator)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _initialized;

    public IReadOnlyList<IncidentRecord> Incidents => correlator.Incidents;

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized) return;
            if (store is SqliteEventStore sqlite)
            {
                await sqlite.InitializeAsync(cancellationToken).ConfigureAwait(false);
                await sqlite.ApplyRetentionAsync(DateTimeOffset.UtcNow, RetentionPolicy.Default, cancellationToken).ConfigureAwait(false);
            }
            correlator.Restore(await store.GetIncidentsAsync(cancellationToken).ConfigureAwait(false));
            _initialized = true;
        }
        finally { _gate.Release(); }
    }

    public async Task<IncidentRecord?> IngestWindowAsync(IEnumerable<ProbeSample> samples,
        IReadOnlyCollection<AgentProfile>? agents = null, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var batch = samples.OrderBy(s => s.TimestampUtc).ToArray();
        if (batch.Length == 0) return null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var sample in batch)
                await store.SaveSampleAsync(sample, cancellationToken).ConfigureAwait(false);
            var before = correlator.Incidents.ToDictionary(i => i.Id);
            var result = correlator.ObserveWindow(batch, agents);
            foreach (var incident in correlator.Incidents)
            {
                if (!before.TryGetValue(incident.Id, out var prior) || prior != incident)
                    await store.SaveIncidentAsync(incident, cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally { _gate.Release(); }
    }

    public async Task RefreshFromStoreAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { correlator.Restore(await store.GetIncidentsAsync(cancellationToken).ConfigureAwait(false)); }
        finally { _gate.Release(); }
    }
}
