using System.Net;

namespace Nds.Core;

public enum ProbeKind { Icmp, Dns, Tcp, Https }
public enum TargetRole { Gateway, PublicIp, DnsResolver, HttpsService, LocalDevice, ExternalEndpoint, Unknown }
public enum IncidentSegment { WanOrUpstream, DnsPath, GatewayOrLan, ClientWifi, MocaBackhaulOrAccessPoint, ExternalEndpoint, Unknown }
public enum IncidentState { Open, Resolved }
public enum IncidentSamplePhase { Before, During, After }

public sealed record MonitorTarget(
    string Id,
    string Name,
    ProbeKind Kind,
    string Host,
    TargetRole Role = TargetRole.Unknown,
    int? Port = null,
    Uri? Uri = null,
    string? AgentId = null,
    string? TopologySegment = null,
    bool Enabled = true)
{
    public MonitorTarget Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Host))
            throw new ArgumentException("Target ID, name, and host are required.");
        if (Kind == ProbeKind.Tcp && (Port is null or < 1 or > 65535))
            throw new ArgumentOutOfRangeException(nameof(Port), "TCP targets require a port from 1 through 65535.");
        if (Kind == ProbeKind.Https && (Uri is null || Uri.Scheme is not ("https" or "http")))
            throw new ArgumentException("HTTP targets require an absolute HTTP or HTTPS URI.");
        return this;
    }
}

public sealed record ProbeSample(
    Guid Id,
    string AgentId,
    string TargetId,
    string TargetName,
    ProbeKind Kind,
    TargetRole Role,
    DateTimeOffset TimestampUtc,
    bool Succeeded,
    double? LatencyMs,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    bool IsSimulated = false,
    string? TopologySegment = null,
    DateTimeOffset? AgentReportedTimestampUtc = null)
{
    public static ProbeSample Create(MonitorTarget target, string agentId, DateTimeOffset timestampUtc,
        bool succeeded, double? latencyMs = null, string? errorCode = null, string? errorMessage = null,
        bool isSimulated = false) => new(Guid.NewGuid(), agentId, target.Id, target.Name, target.Kind,
            target.Role, timestampUtc.ToUniversalTime(), succeeded, latencyMs, errorCode, errorMessage,
            isSimulated, target.TopologySegment);
}

public sealed record ProbeResult(bool Succeeded, double? LatencyMs, string? ErrorCode = null, string? ErrorMessage = null)
{
    public static ProbeResult Success(double latencyMs) => new(true, latencyMs);
    public static ProbeResult Failure(string code, string message, double? latencyMs = null) => new(false, latencyMs, code, message);
}

public sealed record ProbeOptions(TimeSpan Interval, TimeSpan Timeout, int MaxConcurrency = 16,
    TimeSpan? Jitter = null, int FailureBackoffLimit = 3)
{
    public ProbeOptions Validate()
    {
        if (Interval <= TimeSpan.Zero || Interval > TimeSpan.FromDays(1) || Timeout <= TimeSpan.Zero
            || Timeout > TimeSpan.FromMinutes(5) || MaxConcurrency is < 1 or > 256 || FailureBackoffLimit is < 0 or > 10
            || Jitter < TimeSpan.Zero || (Jitter is { } jitter && jitter > Interval))
            throw new ArgumentOutOfRangeException(nameof(Interval), "Intervals must be up to one day, timeouts up to five minutes, concurrency 1–256, backoff 0–10, and jitter no greater than the interval.");
        return this;
    }
}

public sealed record AgentProfile(string Id, string Name, string ConnectionType = "wired",
    string? AccessPointId = null, string? TopologySegment = null, DateTimeOffset? LastSeenUtc = null);

public sealed record AgentRecord(string Id, string Name, string? IdentityThumbprint,
    DateTimeOffset? LastSeenUtc, double? ClockSkewMs, string Status = "unknown",
    string ConnectionType = "unknown", string? AccessPointId = null, string? TopologySegment = null);

public sealed record AgentOutboxBatch(Guid BatchId, string AgentId, DateTimeOffset CreatedUtc,
    IReadOnlyList<ProbeSample> Samples);

public sealed record AgentSyncBatch(Guid BatchId, string AgentId, DateTimeOffset CreatedUtc,
    DateTimeOffset SentAtUtc, double? ClockSkewMs, IReadOnlyList<ProbeSample> Samples)
{
    public AgentSyncBatch Validate()
    {
        if (BatchId == Guid.Empty || string.IsNullOrWhiteSpace(AgentId) || AgentId.Length > 128
            || CreatedUtc == default || SentAtUtc == default || Samples is null || Samples.Count is < 1 or > 500)
            throw new ArgumentException("The agent telemetry batch header or sample count is invalid.");
        if (ClockSkewMs is { } skew && (!double.IsFinite(skew) || Math.Abs(skew) > 86_400_000))
            throw new ArgumentOutOfRangeException(nameof(ClockSkewMs), "Clock skew must be finite and within 24 hours.");

        // Leave room for the maximum supported skew adjustment before storing aligned timestamps.
        var earliest = DateTimeOffset.MinValue.AddDays(1);
        var latest = DateTimeOffset.MaxValue.AddDays(-1);
        foreach (var sample in Samples)
        {
            if (sample is null || sample.Id == Guid.Empty
                || !string.Equals(sample.AgentId, AgentId, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(sample.TargetId) || sample.TargetId.Length > 256
                || string.IsNullOrWhiteSpace(sample.TargetName) || sample.TargetName.Length > 256
                || !Enum.IsDefined(sample.Kind) || !Enum.IsDefined(sample.Role)
                || sample.TimestampUtc < earliest || sample.TimestampUtc > latest
                || sample.LatencyMs is { } latency && (!double.IsFinite(latency) || latency < 0 || latency > 86_400_000)
                || sample.ErrorCode?.Length > 128 || sample.ErrorMessage?.Length > 2048
                || sample.TopologySegment?.Length > 256)
                throw new ArgumentException("The agent telemetry batch contains an invalid sample.", nameof(Samples));
        }
        return this;
    }
}

public sealed record AgentSyncAcknowledgement(bool Accepted, bool Duplicate,
    DateTimeOffset ControllerUtc, double? ClockSkewMs, string? Error = null);

public sealed record DiagnosticRecord(Guid Id, Guid? IncidentId, string Kind, DateTimeOffset TimestampUtc,
    string Source, string PayloadJson);

public sealed record DeviceProfile(string Id, string Name, string Kind, string? ParentId = null,
    string? TopologySegment = null, bool IsManuallyAdded = false, string? IpAddress = null,
    string? MacAddress = null, string? Manufacturer = null, string? ConnectionType = null,
    bool IsDiscovered = false)
{
    public string SourceLabel => IsManuallyAdded ? "Manual" : IsDiscovered ? "Local discovery" : "Imported / unknown";
}

public sealed record IncidentEvidence(string Description, string Source, DateTimeOffset TimestampUtc,
    bool SupportsHypothesis);

public sealed record IncidentSampleSnapshot(ProbeSample Sample, IncidentSamplePhase Phase);

public sealed record IncidentCandidate(IncidentSegment Segment, double Confidence,
    IReadOnlyList<string> ImpactedAgents, IReadOnlyList<string> ImpactedTargets,
    IReadOnlyList<IncidentEvidence> Evidence, IReadOnlyList<string> ContraryEvidence,
    DateTimeOffset StartedUtc, DateTimeOffset EndedUtc, bool IsSimulated)
{
    public TimeSpan Duration => EndedUtc - StartedUtc;
}

public sealed record IncidentRecord(Guid Id, IncidentCandidate Analysis, IncidentState State,
    DateTimeOffset CreatedUtc, DateTimeOffset? ResolvedUtc = null,
    IReadOnlyList<IncidentSampleSnapshot>? ContextSnapshots = null);

public interface IProbe
{
    ProbeKind Kind { get; }
    Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout, CancellationToken cancellationToken);
}

public interface IProbeScheduler
{
    IAsyncEnumerable<ProbeSample> RunAsync(IReadOnlyCollection<MonitorTarget> targets,
        ProbeOptions options, string agentId, CancellationToken cancellationToken);
}

public interface IEventStore
{
    Task SaveSampleAsync(ProbeSample sample, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProbeSample>> GetSamplesAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ProbeSample>> GetRecentSamplesAsync(int limit = 500, CancellationToken cancellationToken = default);
    Task SaveIncidentAsync(IncidentRecord incident, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<IncidentRecord>> GetIncidentsAsync(CancellationToken cancellationToken = default);
    Task SaveDiagnosticAsync(DiagnosticRecord diagnostic, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DiagnosticRecord>> GetDiagnosticsForIncidentAsync(Guid incidentId, CancellationToken cancellationToken = default);
    Task SaveDeviceAsync(DeviceProfile device, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DeviceProfile>> GetDevicesAsync(CancellationToken cancellationToken = default);
    Task<bool> DeleteDeviceAsync(string id, CancellationToken cancellationToken = default);
}

public static class NetworkAddressRules
{
    public static IPAddress ParseAddress(string value) => IPAddress.TryParse(value, out var address)
        ? address
        : throw new FormatException("A literal IP address is required.");
}
