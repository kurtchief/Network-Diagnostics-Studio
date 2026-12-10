using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nds.Core;
using Nds.Probes;
using Nds.Storage;

namespace Nds.Agent;

public sealed record AgentRuntimeOptions(string AgentId, string Name, Uri ControllerUri, string DatabasePath,
    string ClientCertificateThumbprint, StoreLocation CertificateStore,
    IReadOnlyList<MonitorTarget> Targets, ProbeOptions ProbeOptions, int MaximumPendingBatches = 100_000,
    string ConnectionType = "unknown", string? AccessPointId = null, string? TopologySegment = null)
{
    public AgentRuntimeOptions Validate()
    {
        if (string.IsNullOrWhiteSpace(AgentId) || AgentId.Length > 128 || string.IsNullOrWhiteSpace(Name) || Name.Length > 128)
            throw new ArgumentException("Agent ID and name must be between 1 and 128 characters.");
        if (!ControllerUri.IsAbsoluteUri || ControllerUri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(ControllerUri.UserInfo))
            throw new ArgumentException("The controller URL must use HTTPS and may not include credentials.", nameof(ControllerUri));
        if (string.IsNullOrWhiteSpace(DatabasePath)) throw new ArgumentException("A local database path is required.", nameof(DatabasePath));
        _ = CertificateThumbprints.Normalize(ClientCertificateThumbprint);
        if (!Enum.IsDefined(CertificateStore)) throw new ArgumentOutOfRangeException(nameof(CertificateStore));
        if (Targets.Count is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(Targets), "Configure from 1 through 128 probe targets.");
        foreach (var target in Targets) target.Validate();
        ProbeOptions.Validate();
        if (MaximumPendingBatches is < 1 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(MaximumPendingBatches));
        if (string.IsNullOrWhiteSpace(ConnectionType) || ConnectionType.Length > 64
            || AccessPointId?.Length > 128 || TopologySegment?.Length > 128)
            throw new ArgumentException("Agent topology profile fields exceed their allowed lengths.");
        return this;
    }
}

public static class CertificateThumbprints
{
    public static string Normalize(string value)
    {
        var normalized = new string((value ?? string.Empty).Where(character => !char.IsWhiteSpace(character)).ToArray()).ToUpperInvariant();
        if (normalized.Length is not (40 or 64) || normalized.Any(character => !Uri.IsHexDigit(character)))
            throw new FormatException("Certificate thumbprints must contain 40 or 64 hexadecimal characters.");
        return normalized;
    }

    public static X509Certificate2 FindPrivateCertificate(string thumbprint, StoreLocation location, string requiredEkuOid)
    {
        var normalized = Normalize(thumbprint);
        using var store = new X509Store(StoreName.My, location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var matches = store.Certificates.Find(X509FindType.FindByThumbprint, normalized, validOnly: false);
        var certificate = matches.OfType<X509Certificate2>().FirstOrDefault(candidate =>
            candidate.HasPrivateKey && candidate.NotBefore.ToUniversalTime() <= DateTime.UtcNow
            && candidate.NotAfter.ToUniversalTime() >= DateTime.UtcNow
            && HasEnhancedKeyUsage(candidate, requiredEkuOid));
        foreach (var match in matches.OfType<X509Certificate2>())
            if (!ReferenceEquals(match, certificate)) match.Dispose();
        if (certificate is null)
        {
            throw new InvalidOperationException($"No current private certificate with the required usage was found in the {location} personal certificate store.");
        }
        return certificate;
    }

    private static bool HasEnhancedKeyUsage(X509Certificate2 certificate, string requiredOid)
    {
        var usage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        return usage is not null && usage.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == requiredOid);
    }
}

public interface IAgentBatchTransport
{
    Task<AgentSyncAcknowledgement> SendAsync(AgentSyncBatch batch, CancellationToken cancellationToken = default);
}

public sealed class HttpAgentBatchTransport(HttpClient client, Uri controllerUri) : IAgentBatchTransport
{
    private static readonly Uri BatchEndpoint = new("api/v1/telemetry/batches", UriKind.Relative);

    public async Task<AgentSyncAcknowledgement> SendAsync(AgentSyncBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        using var response = await client.PostAsJsonAsync(new Uri(controllerUri, BatchEndpoint), batch, JsonOptions, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Controller returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<AgentSyncAcknowledgement>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Controller returned an empty acknowledgement.");
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

public static class AgentHttpClientFactory
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    public static HttpClient Create(AgentRuntimeOptions options)
    {
        options.Validate();
        var certificate = CertificateThumbprints.FindPrivateCertificate(options.ClientCertificateThumbprint,
            options.CertificateStore, ClientAuthenticationOid);
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            UseProxy = false,
            CheckCertificateRevocationList = true
        };
        handler.ClientCertificates.Add(certificate);
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        return client;
    }
}

public sealed class AgentOutboxPump(SqliteEventStore store, IAgentBatchTransport transport, string agentId,
    ILogger<AgentOutboxPump> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private double? _clockSkewMs;

    public async Task<int> FlushPendingAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var delivered = 0;
            var pending = await store.GetPendingAgentBatchesAsync(100, cancellationToken).ConfigureAwait(false);
            foreach (var row in pending)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var outbox = JsonSerializer.Deserialize<AgentOutboxBatch>(row.PayloadJson, JsonOptions)
                        ?? throw new InvalidDataException("Outbox batch payload was empty.");
                    if (outbox.BatchId != row.Id || !string.Equals(outbox.AgentId, agentId, StringComparison.Ordinal))
                        throw new InvalidDataException("Outbox batch identity did not match the configured agent.");
                    var sentAt = DateTimeOffset.UtcNow;
                    var batch = new AgentSyncBatch(outbox.BatchId, outbox.AgentId, outbox.CreatedUtc, sentAt,
                        _clockSkewMs, outbox.Samples);
                    var acknowledgement = await transport.SendAsync(batch, cancellationToken).ConfigureAwait(false);
                    if (!acknowledgement.Accepted) throw new InvalidDataException(acknowledgement.Error ?? "Controller did not accept the batch.");
                    var receivedAt = DateTimeOffset.UtcNow;
                    if (double.IsFinite(acknowledgement.ClockSkewMs ?? double.NaN)) _clockSkewMs = acknowledgement.ClockSkewMs;
                    else
                    {
                        var agentMidpoint = sentAt + TimeSpan.FromTicks((receivedAt - sentAt).Ticks / 2);
                        _clockSkewMs = (agentMidpoint - acknowledgement.ControllerUtc).TotalMilliseconds;
                    }
                    await store.SaveConfigurationAsync($"agent.clock-skew-ms.v1.{agentId}",
                        JsonSerializer.Serialize(_clockSkewMs, JsonOptions), cancellationToken).ConfigureAwait(false);
                    await store.MarkAgentBatchDeliveredAsync(row.Id, cancellationToken).ConfigureAwait(false);
                    delivered++;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    var errorCode = ex is HttpRequestException { StatusCode: { } status }
                        ? $"http_{(int)status}" : ex.GetType().Name;
                    await store.MarkAgentBatchFailedAsync(row.Id, row.Attempts + 1, errorCode, cancellationToken).ConfigureAwait(false);
                    logger.LogWarning("Agent batch {BatchId} remains in the durable outbox after {ErrorCode}.", row.Id, errorCode);
                }
            }
            return delivered;
        }
        finally { _gate.Release(); }
    }

    public async Task InitializeClockSkewAsync(CancellationToken cancellationToken = default)
    {
        var stored = await store.GetConfigurationAsync($"agent.clock-skew-ms.v1.{agentId}", cancellationToken).ConfigureAwait(false);
        if (stored is not null)
        {
            try { _clockSkewMs = JsonSerializer.Deserialize<double>(stored, JsonOptions); }
            catch (JsonException) { _clockSkewMs = null; }
        }
    }
}

public sealed class AgentMonitoringWorker(AgentRuntimeOptions options, IProbeScheduler scheduler,
    SqliteEventStore store, ILogger<AgentMonitoringWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        options.Validate();
        var buffered = new List<ProbeSample>(32);
        using var flushTimer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        await using var enumerator = scheduler.RunAsync(options.Targets, options.ProbeOptions, options.AgentId, stoppingToken)
            .GetAsyncEnumerator(stoppingToken);
        try
        {
            var nextSample = enumerator.MoveNextAsync().AsTask();
            var nextTick = flushTimer.WaitForNextTickAsync(stoppingToken).AsTask();
            while (!stoppingToken.IsCancellationRequested)
            {
                var completed = await Task.WhenAny(nextSample, nextTick).ConfigureAwait(false);
                var timerElapsed = completed == nextTick;
                if (completed == nextSample)
                {
                    if (!await nextSample.ConfigureAwait(false)) break;
                    buffered.Add(enumerator.Current);
                    nextSample = enumerator.MoveNextAsync().AsTask();
                }
                if (timerElapsed)
                {
                    if (!await nextTick.ConfigureAwait(false)) break;
                    nextTick = flushTimer.WaitForNextTickAsync(stoppingToken).AsTask();
                }
                if (buffered.Count >= 32 || timerElapsed && buffered.Count > 0)
                    await PersistBufferedAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            if (buffered.Count > 0) await PersistBufferedAsync(CancellationToken.None).ConfigureAwait(false);
        }

        async Task PersistBufferedAsync(CancellationToken cancellationToken)
        {
            if (buffered.Count == 0) return;
            var batch = buffered.ToArray();
            try
            {
                await store.SaveAgentSamplesAndEnqueueAsync(batch, options.MaximumPendingBatches, cancellationToken).ConfigureAwait(false);
                buffered.Clear();
            }
            catch (Exception ex)
            {
                logger.LogError("Agent {AgentId} could not atomically persist {SampleCount} samples and their upload batch ({ErrorType}).",
                    options.AgentId, batch.Length, ex.GetType().Name);
                throw;
            }
        }
    }
}

public sealed class AgentSyncWorker(AgentOutboxPump pump, ILogger<AgentSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await pump.InitializeClockSkewAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var delivered = await pump.FlushPendingAsync(stoppingToken).ConfigureAwait(false);
                if (delivered > 0) logger.LogInformation("Synchronized {BatchCount} agent telemetry batches.", delivered);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning("Agent synchronization pass failed ({ErrorType}).", ex.GetType().Name); }
            await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false);
        }
    }
}
