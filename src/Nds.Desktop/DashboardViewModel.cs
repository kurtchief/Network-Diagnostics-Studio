using System.Collections.ObjectModel;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Probes;
using Nds.Storage;

namespace Nds.Desktop;

public sealed class DashboardViewModel : ObservableObject, IAsyncDisposable
{
    private const string TargetsConfigurationKey = "monitor.targets.v1";
    private readonly IProbeScheduler _scheduler;
    private readonly SqliteEventStore _store;
    private readonly IncidentStoreCoordinator _coordinator;
    private readonly IncidentDiagnosticQueue _diagnosticQueue;
    private readonly ILogger<DashboardViewModel> _logger;
    private readonly List<ProbeSample> _history = [];
    private readonly HashSet<Guid> _diagnosticQueued = [];
    private readonly Queue<Guid> _diagnosticQueueOrder = [];
    private CancellationTokenSource? _monitorCancellation;
    private Task? _monitorTask;
    private IncidentRecord? _selectedIncident;
    private IncidentRow? _selectedIncidentRow;
    private bool _isRunning;
    private string _statusText = "Add one or more targets to begin monitoring.";
    private DateTimeOffset? _lastUpdated;
    private int _probeIntervalSeconds = 5;
    private int _probeTimeoutSeconds = 2;
    private int _maxConcurrency = 12;
    private string _themeName = "Dark";

    public DashboardViewModel(IProbeScheduler scheduler, SqliteEventStore store,
        IncidentStoreCoordinator coordinator, IncidentDiagnosticQueue diagnosticQueue,
        ILogger<DashboardViewModel> logger)
    {
        _scheduler = scheduler;
        _store = store;
        _coordinator = coordinator;
        _diagnosticQueue = diagnosticQueue;
        _logger = logger;
        StartCommand = new AsyncCommand(StartMonitoringAsync, () => Targets.Count > 0 && !IsRunning);
        StopCommand = new AsyncCommand(StopMonitoringAsync, () => IsRunning);
        RefreshDiagnosticsCommand = new AsyncCommand(() => RefreshSelectedDiagnosticsAsync());
        RemoveTargetCommand = new RelayCommand(RemoveTarget, value => value is MonitorTarget && !IsRunning);
    }

    public ObservableCollection<MonitorTarget> Targets { get; } = [];
    public ObservableCollection<ProbeSampleRow> RecentSamples { get; } = [];
    public ObservableCollection<IncidentRow> Incidents { get; } = [];
    public ObservableCollection<DiagnosticRow> SelectedDiagnostics { get; } = [];
    public IReadOnlyList<ProbeSample> ChartSamples => _history.Where(s => s.Succeeded && s.LatencyMs is not null)
        .TakeLast(60).ToArray();

    public AsyncCommand StartCommand { get; }
    public AsyncCommand StopCommand { get; }
    public AsyncCommand RefreshDiagnosticsCommand { get; }
    public RelayCommand RemoveTargetCommand { get; }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            Raise(nameof(StatusBadge));
            StartCommand.NotifyCanExecuteChanged();
            StopCommand.NotifyCanExecuteChanged();
            RemoveTargetCommand.NotifyCanExecuteChanged();
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public string StatusBadge => IsRunning ? "MONITORING" : "PAUSED";
    public DateTimeOffset? LastUpdated { get => _lastUpdated; private set => Set(ref _lastUpdated, value); }
    public string LastUpdatedText => LastUpdated is { } time ? time.ToLocalTime().ToString("MMM d, HH:mm:ss") : "No samples yet";
    public int ProbeIntervalSeconds { get => _probeIntervalSeconds; set => Set(ref _probeIntervalSeconds, Math.Clamp(value, 1, 3600)); }
    public int ProbeTimeoutSeconds { get => _probeTimeoutSeconds; set => Set(ref _probeTimeoutSeconds, Math.Clamp(value, 1, 300)); }
    public int MaxConcurrency { get => _maxConcurrency; set => Set(ref _maxConcurrency, Math.Clamp(value, 1, 256)); }
    public int TargetCount => Targets.Count;
    public int IncidentCount => Incidents.Count;
    public string SuccessRateText
    {
        get
        {
            var samples = RecentSamples.Take(100).ToArray();
            if (samples.Length == 0) return "—";
            return $"{samples.Count(s => s.Sample.Succeeded) * 100d / samples.Length:0}%";
        }
    }
    public string AverageLatencyText
    {
        get
        {
            var values = RecentSamples.Take(100).Where(s => s.Sample.Succeeded && s.Sample.LatencyMs is not null)
                .Select(s => s.Sample.LatencyMs!.Value).ToArray();
            return values.Length == 0 ? "—" : $"{values.Average():0.0} ms";
        }
    }

    public IncidentRecord? SelectedIncident
    {
        get => _selectedIncident;
        set => Set(ref _selectedIncident, value);
    }

    public IncidentRow? SelectedIncidentRow
    {
        get => _selectedIncidentRow;
        set
        {
            if (!Set(ref _selectedIncidentRow, value)) return;
            SelectedIncident = value?.Incident;
            _ = RefreshSelectedDiagnosticsAsync();
        }
    }

    public string ThemeName { get => _themeName; set => Set(ref _themeName, value); }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _coordinator.InitializeAsync(cancellationToken).ConfigureAwait(true);
        var json = await _store.GetConfigurationAsync(TargetsConfigurationKey, cancellationToken).ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                foreach (var target in JsonSerializer.Deserialize<List<MonitorTarget>>(json) ?? [])
                {
                    target.Validate();
                    Targets.Add(target);
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                _logger.LogWarning(ex, "Saved target configuration was invalid; the dashboard opened without targets.");
                StatusText = "Saved target settings could not be loaded. Add a target to continue.";
            }
        }
        RefreshIncidents();
        Raise(nameof(TargetCount));
        StartCommand.NotifyCanExecuteChanged();
    }

    public async Task AddTargetAsync(MonitorTarget target, CancellationToken cancellationToken = default)
    {
        target.Validate();
        if (Targets.Any(existing => string.Equals(existing.Id, target.Id, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A target with this ID already exists.");
        Targets.Add(target);
        await SaveTargetsAsync(cancellationToken).ConfigureAwait(true);
        StatusText = $"{target.Name} added. Start monitoring when you are ready.";
        Raise(nameof(TargetCount));
        StartCommand.NotifyCanExecuteChanged();
    }

    private void RemoveTarget(object? value)
    {
        if (value is not MonitorTarget target || IsRunning) return;
        Targets.Remove(target);
        _ = SaveTargetsAndRefreshAsync();
    }

    private async Task SaveTargetsAndRefreshAsync()
    {
        try { await SaveTargetsAsync(); }
        catch (Exception ex) { _logger.LogError(ex, "Could not save the target list."); StatusText = "Could not save targets. Check the local database and try again."; }
        Raise(nameof(TargetCount));
        StartCommand.NotifyCanExecuteChanged();
    }

    private Task SaveTargetsAsync(CancellationToken cancellationToken = default) =>
        _store.SaveConfigurationAsync(TargetsConfigurationKey, JsonSerializer.Serialize(Targets), cancellationToken);

    private Task StartMonitoringAsync()
    {
        if (Targets.Count == 0) return Task.CompletedTask;
        var options = new ProbeOptions(TimeSpan.FromSeconds(ProbeIntervalSeconds), TimeSpan.FromSeconds(ProbeTimeoutSeconds),
            MaxConcurrency, TimeSpan.FromMilliseconds(300), FailureBackoffLimit: 4).Validate();
        _monitorCancellation?.Dispose();
        _monitorCancellation = new CancellationTokenSource();
        IsRunning = true;
        StatusText = $"Monitoring {Targets.Count} targets. Samples are saved locally.";
        _monitorTask = MonitorAsync(options, _monitorCancellation.Token);
        return Task.CompletedTask;
    }

    private async Task StopMonitoringAsync()
    {
        if (_monitorCancellation is null) return;
        _monitorCancellation.Cancel();
        if (_monitorTask is not null)
        {
            try { await _monitorTask; }
            catch (OperationCanceledException) { }
        }
        _monitorCancellation.Dispose();
        _monitorCancellation = null;
        _monitorTask = null;
        IsRunning = false;
        StatusText = "Monitoring paused. Samples remain in the local database.";
    }

    private async Task MonitorAsync(ProbeOptions options, CancellationToken cancellationToken)
    {
        var buffered = new List<ProbeSample>();
        var window = new List<ProbeSample>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        await using var enumerator = _scheduler.RunAsync(Targets.ToArray(), options, "local", cancellationToken)
            .GetAsyncEnumerator(cancellationToken);
        try
        {
            var moveNext = enumerator.MoveNextAsync().AsTask();
            var tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
            while (!cancellationToken.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(moveNext, tick);
                if (completed == moveNext)
                {
                    if (!await moveNext) break;
                    var sample = enumerator.Current;
                    buffered.Add(sample);
                    AddSample(sample);
                    moveNext = enumerator.MoveNextAsync().AsTask();
                }
                if (completed == tick)
                {
                    if (!await tick) break;
                    if (buffered.Count > 0)
                    {
                        window.AddRange(buffered);
                        buffered.Clear();
                        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-15);
                        window.RemoveAll(s => s.TimestampUtc < cutoff);
                        var incident = await _coordinator.IngestWindowAsync(window.ToArray(),
                            [new AgentProfile("local", Environment.MachineName, "unknown")], cancellationToken);
                        if (incident is { State: IncidentState.Open }) QueueDiagnostics(incident);
                        RefreshIncidents();
                        StatusText = $"Monitoring {Targets.Count} targets. Latest sample {_history[^1].TimestampUtc.ToLocalTime():HH:mm:ss}.";
                    }
                    tick = timer.WaitForNextTickAsync(cancellationToken).AsTask();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Monitoring loop stopped unexpectedly.");
            StatusText = $"Monitoring stopped after an error: {ex.Message}";
        }
        finally
        {
            IsRunning = false;
            StopCommand.NotifyCanExecuteChanged();
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    private void QueueDiagnostics(IncidentRecord incident)
    {
        if (!_diagnosticQueued.Add(incident.Id)) return;
        _diagnosticQueueOrder.Enqueue(incident.Id);
        while (_diagnosticQueueOrder.Count > 1024) _diagnosticQueued.Remove(_diagnosticQueueOrder.Dequeue());
        var impacted = incident.Analysis.ImpactedTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relevantTargets = Targets.Where(target => impacted.Count == 0 || impacted.Contains(target.Id) || impacted.Contains(target.Name)).ToArray();
        if (relevantTargets.Length == 0) relevantTargets = Targets.ToArray();
        if (_diagnosticQueue.TryEnqueue(new IncidentDiagnosticRequest(incident, relevantTargets.Take(128).ToArray()))) return;
        _diagnosticQueued.Remove(incident.Id);
        StatusText = "The bounded incident diagnostics queue is full. Samples are saved, but diagnostics were not scheduled.";
        _logger.LogWarning("Diagnostic queue is full; skipping diagnostic request for incident {IncidentId}.", incident.Id);
    }

    private void AddSample(ProbeSample sample)
    {
        RecentSamples.Insert(0, new ProbeSampleRow(sample));
        if (RecentSamples.Count > 150) RecentSamples.RemoveAt(RecentSamples.Count - 1);
        _history.Add(sample);
        if (_history.Count > 500) _history.RemoveAt(0);
        LastUpdated = sample.TimestampUtc;
        Raise(nameof(LastUpdatedText));
        Raise(nameof(SuccessRateText));
        Raise(nameof(AverageLatencyText));
        Raise(nameof(ChartSamples));
    }

    private void RefreshIncidents()
    {
        var selectedId = SelectedIncident?.Id;
        Incidents.Clear();
        foreach (var incident in _coordinator.Incidents)
            Incidents.Add(new IncidentRow(incident));
        SelectedIncidentRow = Incidents.FirstOrDefault(i => i.Incident.Id == selectedId) ?? Incidents.FirstOrDefault();
        Raise(nameof(IncidentCount));
    }

    public async Task RefreshSelectedDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        SelectedDiagnostics.Clear();
        if (SelectedIncident is null) return;
        try
        {
            var records = await _store.GetDiagnosticsForIncidentAsync(SelectedIncident.Id, cancellationToken).ConfigureAwait(true);
            foreach (var record in records) SelectedDiagnostics.Add(new DiagnosticRow(record));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh diagnostics for incident {IncidentId}.", SelectedIncident.Id);
            StatusText = "Saved incident diagnostics could not be loaded. Check the local database.";
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_monitorCancellation is not null) await StopMonitoringAsync();
    }
}

public sealed record ProbeSampleRow(ProbeSample Sample)
{
    public string TimeText => Sample.TimestampUtc.ToLocalTime().ToString("HH:mm:ss.fff");
    public string StateText => Sample.Succeeded ? "REACHABLE" : "FAILED";
    public string LatencyText => Sample.LatencyMs is { } value ? $"{value:0.0} ms" : "—";
    public string SourceText => Sample.IsSimulated ? "SIMULATED" : $"{Sample.AgentId} · {Sample.Kind}";
}

public sealed record IncidentRow(IncidentRecord Incident)
{
    public string SegmentText => Incident.Analysis.Segment switch
    {
        IncidentSegment.WanOrUpstream => "WAN / upstream path",
        IncidentSegment.DnsPath => "DNS path",
        IncidentSegment.GatewayOrLan => "Gateway / LAN",
        IncidentSegment.ClientWifi => "Client Wi-Fi / AP path",
        IncidentSegment.MocaBackhaulOrAccessPoint => "MoCA backhaul / access point",
        IncidentSegment.ExternalEndpoint => "External endpoint",
        _ => "Unknown segment"
    };
    public string StateText => Incident.State == IncidentState.Open ? "OPEN" : "RESOLVED";
    public string ConfidenceText => $"{Incident.Analysis.Confidence:P0} heuristic";
    public string TimeText => Incident.Analysis.StartedUtc.ToLocalTime().ToString("MMM d · HH:mm:ss");
    public string SimulationText => Incident.Analysis.IsSimulated ? "SIMULATED" : "LIVE OBSERVATIONS";
}

public sealed record DiagnosticRow(DiagnosticRecord Diagnostic)
{
    public string TimeText => Diagnostic.TimestampUtc.ToLocalTime().ToString("HH:mm:ss");
    public string PayloadPreview
    {
        get
        {
            try { return JsonDocument.Parse(Diagnostic.PayloadJson).RootElement.ToString(); }
            catch (JsonException) { return Diagnostic.PayloadJson; }
        }
    }
}
