using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Storage;

namespace Nds.Desktop;

public sealed class IncidentDiagnosticWorker(IncidentDiagnosticQueue queue,
    IEnumerable<IDiagnosticProvider> providers, SqliteEventStore store,
    ILogger<IncidentDiagnosticWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in queue.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var provider in providers)
            {
                stoppingToken.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(provider.Kind == "traceroute" ? TimeSpan.FromSeconds(45) : TimeSpan.FromSeconds(15));
                try
                {
                    var result = await provider.ExecuteAsync(request, timeout.Token).ConfigureAwait(false);
                    await store.SaveDiagnosticAsync(result, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Incident diagnostic provider {DiagnosticKind} did not complete for {IncidentId}.", provider.Kind, request.Incident.Id);
                    var failure = new DiagnosticRecord(Guid.NewGuid(), request.Incident.Id, provider.Kind,
                        DateTimeOffset.UtcNow, "diagnostic provider", JsonSerializer.Serialize(new
                        {
                            status = "unavailable",
                            error = ex.Message,
                            timedOut = timeout.IsCancellationRequested,
                            source = provider.GetType().Name
                        }, JsonOptions));
                    try { await store.SaveDiagnosticAsync(failure, stoppingToken).ConfigureAwait(false); }
                    catch (Exception storageError) when (!stoppingToken.IsCancellationRequested)
                    {
                        logger.LogError(storageError, "Could not persist failed diagnostic record for {IncidentId}.", request.Incident.Id);
                    }
                }
            }
        }
    }
}
