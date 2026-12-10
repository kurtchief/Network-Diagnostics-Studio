using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nds.Core;
using Nds.Storage;

namespace Nds.Agent;

public sealed record AgentControllerHostOptions(IPAddress ListenAddress, int Port, X509Certificate2 ServerCertificate)
{
    public AgentControllerHostOptions Validate()
    {
        ArgumentNullException.ThrowIfNull(ListenAddress);
        ArgumentNullException.ThrowIfNull(ServerCertificate);
        if (Port is < 0 or > 65535) throw new ArgumentOutOfRangeException(nameof(Port));
        if (!ServerCertificate.HasPrivateKey) throw new ArgumentException("The HTTPS server certificate must include its private key.", nameof(ServerCertificate));
        var now = DateTime.UtcNow;
        if (ServerCertificate.NotBefore.ToUniversalTime() > now || ServerCertificate.NotAfter.ToUniversalTime() < now)
            throw new ArgumentException("The HTTPS server certificate is not currently valid.", nameof(ServerCertificate));
        var serverAuthenticationOid = "1.3.6.1.5.5.7.3.1";
        if (!ServerCertificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension =>
                extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == serverAuthenticationOid)))
            throw new ArgumentException("The HTTPS server certificate must include the Server Authentication EKU.", nameof(ServerCertificate));
        return this;
    }
}

public static class AgentControllerServer
{
    public const string BatchPath = "/api/v1/telemetry/batches";
    private const long MaximumRequestBytes = 2 * 1024 * 1024;
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    public static Task<WebApplication> StartAsync(AgentControllerHostOptions options, SqliteEventStore store,
        CancellationToken cancellationToken = default) => StartCoreAsync(options, store, null, cancellationToken);

    internal static Task<WebApplication> StartForTestsAsync(AgentControllerHostOptions options, SqliteEventStore store,
        Func<X509Certificate2?, X509Chain?, SslPolicyErrors, bool> clientCertificateValidation,
        CancellationToken cancellationToken = default) => StartCoreAsync(options, store, clientCertificateValidation, cancellationToken);

    private static async Task<WebApplication> StartCoreAsync(AgentControllerHostOptions options, SqliteEventStore store,
        Func<X509Certificate2?, X509Chain?, SslPolicyErrors, bool>? testCertificateValidation,
        CancellationToken cancellationToken)
    {
        options.Validate();
        ArgumentNullException.ThrowIfNull(store);
        await store.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var incidentCoordinator = new IncidentStoreCoordinator(store, new IncidentCorrelator());
        await incidentCoordinator.InitializeAsync(cancellationToken).ConfigureAwait(false);
        var analysisGate = new SemaphoreSlim(1, 1);
        await ProcessUnanalyzedBatchesAsync(store, incidentCoordinator, analysisGate, cancellationToken).ConfigureAwait(false);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(AgentControllerServer).Assembly.FullName
        });
        if (testCertificateValidation is not null) builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = MaximumRequestBytes;
            server.Limits.MaxConcurrentConnections = 64;
            server.Listen(options.ListenAddress, options.Port, listen => listen.UseHttps(options.ServerCertificate, https =>
            {
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.CheckCertificateRevocation = true;
                https.ClientCertificateValidation = testCertificateValidation ??
                    ((_, _, errors) => errors == SslPolicyErrors.None);
            }));
        });
        builder.Services.Configure<JsonOptions>(json => json.SerializerOptions.MaxDepth = 32);
        var application = builder.Build();
        application.MapGet("/api/v1/health", () => Results.Ok(new { status = "ready", utc = DateTimeOffset.UtcNow }));
        application.MapPost(BatchPath, async (HttpContext context, AgentSyncBatch? batch) =>
        {
            var certificate = await context.Connection.GetClientCertificateAsync(context.RequestAborted).ConfigureAwait(false);
            if (certificate is null || !CertificateHasUsage(certificate, ClientAuthenticationOid))
                return Results.Unauthorized();
            if (batch is null) return Results.BadRequest(new { error = "batch_invalid" });
            var thumbprint = CertificateThumbprints.Normalize(certificate.Thumbprint ?? string.Empty);
            var agents = await store.GetAgentsAsync(context.RequestAborted).ConfigureAwait(false);
            var trusted = agents.FirstOrDefault(agent => string.Equals(
                NormalizeMaybeThumbprint(agent.IdentityThumbprint), thumbprint, StringComparison.Ordinal));
            if (trusted is null || !string.Equals(trusted.Id, batch.AgentId, StringComparison.Ordinal)
                || !(trusted.Status.Equals("trusted", StringComparison.OrdinalIgnoreCase)
                    || trusted.Status.Equals("connected", StringComparison.OrdinalIgnoreCase)))
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!TryValidateBatch(batch, out var validationError)) return Results.BadRequest(new { error = validationError });
            var receivedUtc = DateTimeOffset.UtcNow;
            try
            {
                var duplicate = await store.AcceptAgentBatchAsync(batch, receivedUtc, context.RequestAborted).ConfigureAwait(false);
                await ProcessUnanalyzedBatchesAsync(store, incidentCoordinator, analysisGate, context.RequestAborted).ConfigureAwait(false);
                return Results.Ok(new AgentSyncAcknowledgement(true, duplicate, DateTimeOffset.UtcNow, null));
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new { error = "batch_invalid" });
            }
            catch (InvalidOperationException)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
        }).DisableAntiforgery();
        await application.StartAsync(cancellationToken).ConfigureAwait(false);
        return application;
    }

    private static string NormalizeMaybeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint)) return string.Empty;
        try { return CertificateThumbprints.Normalize(thumbprint); }
        catch (FormatException) { return string.Empty; }
    }

    private static bool CertificateHasUsage(X509Certificate2 certificate, string requiredOid) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any(extension =>
            extension.EnhancedKeyUsages.Cast<System.Security.Cryptography.Oid>().Any(oid => oid.Value == requiredOid));

    private static bool TryValidateBatch(AgentSyncBatch? batch, out string error)
    {
        error = "batch_invalid";
        if (batch is null) return false;
        try { batch.Validate(); }
        catch (ArgumentException) { return false; }
        var now = DateTimeOffset.UtcNow;
        if (batch.SentAtUtc < now.AddDays(-7) || batch.SentAtUtc > now.AddDays(7)) return false;
        error = string.Empty;
        return true;
    }

    private static async Task ProcessUnanalyzedBatchesAsync(SqliteEventStore store, IncidentStoreCoordinator coordinator,
        SemaphoreSlim analysisGate, CancellationToken cancellationToken)
    {
        await analysisGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var batches = await store.GetUnprocessedAgentBatchesAsync(100, cancellationToken).ConfigureAwait(false);
                if (batches.Count == 0) return;
                var profiles = (await store.GetAgentsAsync(cancellationToken).ConfigureAwait(false))
                    .Select(agent => new AgentProfile(agent.Id, agent.Name, agent.ConnectionType,
                        agent.AccessPointId, agent.TopologySegment, agent.LastSeenUtc)).ToArray();
                foreach (var batch in batches)
                {
                    var skew = batch.ClockSkewMs is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : TimeSpan.Zero;
                    var aligned = batch.Samples.Select(sample => batch.ClockSkewMs is null ? sample : sample with
                    {
                        TimestampUtc = sample.TimestampUtc - skew,
                        AgentReportedTimestampUtc = sample.TimestampUtc
                    }).OrderBy(sample => sample.TimestampUtc).ToArray();
                    foreach (var group in BuildTimeGroups(aligned))
                    {
                        var from = group[0].TimestampUtc - TimeSpan.FromSeconds(15);
                        var to = group[^1].TimestampUtc + TimeSpan.FromSeconds(15);
                        var synchronized = await store.GetSamplesAsync(from, to, cancellationToken).ConfigureAwait(false);
                        if (synchronized.Count > 0)
                            await coordinator.IngestWindowAsync(synchronized, profiles, cancellationToken).ConfigureAwait(false);
                    }
                    await store.MarkAgentBatchAnalyzedAsync(batch.BatchId, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        finally { analysisGate.Release(); }

        static IEnumerable<IReadOnlyList<ProbeSample>> BuildTimeGroups(IReadOnlyList<ProbeSample> samples)
        {
            var group = new List<ProbeSample>();
            foreach (var sample in samples)
            {
                if (group.Count > 0 && sample.TimestampUtc - group[0].TimestampUtc > TimeSpan.FromSeconds(5))
                {
                    yield return group.ToArray();
                    group.Clear();
                }
                group.Add(sample);
            }
            if (group.Count > 0) yield return group.ToArray();
        }
    }
}
