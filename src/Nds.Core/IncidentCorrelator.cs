namespace Nds.Core;

public sealed record IncidentCorrelationOptions(TimeSpan ContextBefore, TimeSpan ContextRetention,
    TimeSpan DeduplicationWindow, int HealthyWindowsToResolve = 2, int MaxHistorySamples = 10_000)
{
    public static IncidentCorrelationOptions Default { get; } = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(2));

    public IncidentCorrelationOptions Validate()
    {
        if (ContextBefore < TimeSpan.Zero || ContextRetention <= TimeSpan.Zero || ContextBefore > ContextRetention
            || DeduplicationWindow < TimeSpan.Zero || HealthyWindowsToResolve is < 1 or > 10
            || MaxHistorySamples is < 100 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(ContextRetention), "Incident retention and dedupe limits are invalid.");
        return this;
    }
}

/// <summary>Deduplicates correlated windows, confirms recovery, and retains bounded pre/during/post samples.</summary>
public sealed class IncidentCorrelator
{
    private readonly object _gate = new();
    private readonly IncidentAnalyzer _analyzer;
    private readonly IncidentCorrelationOptions _options;
    private readonly List<ProbeSample> _history = [];
    private readonly HashSet<Guid> _sampleIds = [];
    private readonly Dictionary<Guid, IncidentRecord> _records = [];
    private readonly Dictionary<IncidentSegment, Guid> _open = [];
    private readonly Dictionary<IncidentSegment, int> _healthyWindows = [];
    private readonly Dictionary<IncidentSegment, DateTimeOffset> _firstRecoveryAt = [];

    public IncidentCorrelator(IncidentAnalyzer? analyzer = null, IncidentCorrelationOptions? options = null)
    {
        _analyzer = analyzer ?? new IncidentAnalyzer();
        _options = (options ?? IncidentCorrelationOptions.Default).Validate();
    }

    public IReadOnlyList<IncidentRecord> Incidents
    {
        get { lock (_gate) return _records.Values.OrderByDescending(r => r.Analysis.StartedUtc).ToArray(); }
    }

    public void Restore(IEnumerable<IncidentRecord> incidents)
    {
        lock (_gate)
        {
            foreach (var incident in incidents)
            {
                _records[incident.Id] = incident;
                if (incident.State == IncidentState.Open) _open[incident.Analysis.Segment] = incident.Id;
                foreach (var snapshot in incident.ContextSnapshots ?? [])
                    AddHistory(snapshot.Sample);
            }
        }
    }

    /// <summary>Ingests one synchronized observation window and returns the updated or newly opened incident, if any.</summary>
    public IncidentRecord? ObserveWindow(IEnumerable<ProbeSample> input, IReadOnlyCollection<AgentProfile>? agents = null)
    {
        var batch = input.OrderBy(s => s.TimestampUtc).ToArray();
        if (batch.Length == 0) return null;
        lock (_gate)
        {
            foreach (var sample in batch) AddHistory(sample);
            TrimHistory(batch[^1].TimestampUtc);

            var candidate = _analyzer.Analyze(batch, agents);
            if (candidate is not null)
            {
                ResetRecovery(candidate.Segment);
                var record = Upsert(candidate, batch[^1].TimestampUtc);
                _records[record.Id] = record;
                return record;
            }

            if (batch.All(s => s.Succeeded))
            {
                foreach (var (segment, id) in _open.ToArray())
                {
                    var current = _records[id];
                    var successAt = batch[0].TimestampUtc;
                    _healthyWindows[segment] = _healthyWindows.GetValueOrDefault(segment) + 1;
                    _firstRecoveryAt.TryAdd(segment, successAt);
                    if (_healthyWindows[segment] >= _options.HealthyWindowsToResolve)
                    {
                        var end = _firstRecoveryAt[segment] < current.Analysis.StartedUtc
                            ? current.Analysis.StartedUtc : _firstRecoveryAt[segment];
                        var evidence = current.Analysis.Evidence.Append(new IncidentEvidence(
                            $"All probes in the observation window succeeded for {_options.HealthyWindowsToResolve} consecutive windows; incident marked resolved.",
                            "correlated probe observations", batch[^1].TimestampUtc, false)).ToArray();
                        var resolvedAnalysis = current.Analysis with { EndedUtc = end, Evidence = evidence };
                        var resolved = current with { Analysis = resolvedAnalysis, State = IncidentState.Resolved,
                            ResolvedUtc = batch[^1].TimestampUtc };
                        _records[id] = WithSnapshots(resolved, batch[^1].TimestampUtc);
                        _open.Remove(segment);
                        ResetRecovery(segment);
                    }
                    else
                    {
                        _records[id] = WithSnapshots(current, batch[^1].TimestampUtc);
                    }
                }
            }
            else
            {
                foreach (var segment in _open.Keys.ToArray()) ResetRecovery(segment);
                foreach (var id in _open.Values.ToArray())
                    _records[id] = WithSnapshots(_records[id], batch[^1].TimestampUtc);
            }
            return null;
        }
    }

    private IncidentRecord Upsert(IncidentCandidate candidate, DateTimeOffset now)
    {
        if (_open.TryGetValue(candidate.Segment, out var openId))
        {
            var open = _records[openId];
            return WithSnapshots(open with { Analysis = Merge(open.Analysis, candidate) }, now);
        }

        var previous = _records.Values.Where(r => r.Analysis.Segment == candidate.Segment
                && r.State == IncidentState.Resolved && r.ResolvedUtc is { } resolved
                && candidate.StartedUtc - resolved <= _options.DeduplicationWindow)
            .OrderByDescending(r => r.ResolvedUtc).FirstOrDefault();
        var incident = previous is null
            ? new IncidentRecord(Guid.NewGuid(), candidate, IncidentState.Open, now)
            : previous with { Analysis = Merge(previous.Analysis, candidate), State = IncidentState.Open, ResolvedUtc = null };
        _open[candidate.Segment] = incident.Id;
        return WithSnapshots(incident, now);
    }

    private IncidentRecord WithSnapshots(IncidentRecord record, DateTimeOffset asOf)
    {
        var lowerBound = record.Analysis.StartedUtc - _options.ContextBefore;
        var upperBound = record.State == IncidentState.Resolved ? record.ResolvedUtc ?? asOf : asOf;
        var snapshots = _history.Where(s => s.TimestampUtc >= lowerBound && s.TimestampUtc <= upperBound)
            .OrderBy(s => s.TimestampUtc)
            .Select(s => new IncidentSampleSnapshot(s, s.TimestampUtc < record.Analysis.StartedUtc
                ? IncidentSamplePhase.Before
                : s.TimestampUtc <= record.Analysis.EndedUtc ? IncidentSamplePhase.During : IncidentSamplePhase.After))
            .ToArray();
        return record with { ContextSnapshots = snapshots };
    }

    private void AddHistory(ProbeSample sample)
    {
        if (_sampleIds.Add(sample.Id)) _history.Add(sample);
    }

    private void TrimHistory(DateTimeOffset latest)
    {
        var cutoff = latest - _options.ContextRetention;
        _history.RemoveAll(s => s.TimestampUtc < cutoff);
        _sampleIds.Clear();
        foreach (var sample in _history) _sampleIds.Add(sample.Id);
        if (_history.Count > _options.MaxHistorySamples)
        {
            _history.RemoveRange(0, _history.Count - _options.MaxHistorySamples);
            _sampleIds.Clear();
            foreach (var sample in _history) _sampleIds.Add(sample.Id);
        }
    }

    private void ResetRecovery(IncidentSegment segment)
    {
        _healthyWindows.Remove(segment);
        _firstRecoveryAt.Remove(segment);
    }

    private static IncidentCandidate Merge(IncidentCandidate current, IncidentCandidate next) => current with
    {
        Confidence = Math.Max(current.Confidence, next.Confidence),
        ImpactedAgents = current.ImpactedAgents.Concat(next.ImpactedAgents).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        ImpactedTargets = current.ImpactedTargets.Concat(next.ImpactedTargets).Distinct(StringComparer.OrdinalIgnoreCase).Order().ToArray(),
        Evidence = current.Evidence.Concat(next.Evidence).DistinctBy(e => (e.Description, e.Source)).ToArray(),
        ContraryEvidence = current.ContraryEvidence.Concat(next.ContraryEvidence).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
        StartedUtc = current.StartedUtc <= next.StartedUtc ? current.StartedUtc : next.StartedUtc,
        EndedUtc = current.EndedUtc >= next.EndedUtc ? current.EndedUtc : next.EndedUtc,
        IsSimulated = current.IsSimulated || next.IsSimulated
    };
}
