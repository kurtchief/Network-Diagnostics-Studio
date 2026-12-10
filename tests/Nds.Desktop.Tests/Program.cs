using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nds.Core;
using Nds.Desktop;
using Nds.Diagnostics;
using Nds.Probes;
using Nds.Storage;

var folder = Path.Combine(Path.GetTempPath(), "nds-desktop-tests", Guid.NewGuid().ToString("N"));
var database = Path.Combine(folder, "dashboard.db");
Directory.CreateDirectory(folder);
try
{
    var store = new SqliteEventStore(database);
    var coordinator = new IncidentStoreCoordinator(store, new IncidentCorrelator());
    var viewModel = new DashboardViewModel(new ProbeScheduler([]), store, coordinator, new IncidentDiagnosticQueue(),
        NullLogger<DashboardViewModel>.Instance);
    await viewModel.InitializeAsync();
    Check(viewModel.TargetCount == 0, "A new dashboard should start without unconfigured network targets.");
    Check(!viewModel.StartCommand.CanExecute(null), "Monitoring must be disabled before a target is configured.");
    await viewModel.TrustAgentAsync("desktop-agent", "Remote monitor", new string('A', 40));
    Check(viewModel.Agents.Count == 1 && viewModel.Agents[0].StatusText.Contains("awaiting first sync", StringComparison.Ordinal),
        "Trusted agent identities should appear with an accurate initial status.");
    await ThrowsAsync<InvalidOperationException>(() => viewModel.TrustAgentAsync("duplicate-agent", "Duplicate", new string('A', 40)));
    var remoteSample = ProbeSample.Create(new MonitorTarget("remote-gateway", "Remote gateway", ProbeKind.Icmp,
        "192.0.2.1", TargetRole.Gateway), "desktop-agent", DateTimeOffset.UtcNow, true, 2.5);
    await store.SaveSampleAsync(remoteSample);
    await viewModel.RefreshRemoteDataAsync();
    Check(viewModel.RecentSamples.Any(row => row.Sample.Id == remoteSample.Id),
        "Controller telemetry from the shared database should appear after refresh.");
    viewModel.SelectedAgentRow = viewModel.Agents[0];
    await viewModel.RevokeSelectedAgentAsync();
    Check(viewModel.Agents.Count == 0, "Revoking an agent should remove its local trust record.");

    var target = new MonitorTarget("desktop-test-dns", "Local resolver", ProbeKind.Dns, "localhost", TargetRole.DnsResolver);
    await viewModel.AddTargetAsync(target);
    Check(viewModel.TargetCount == 1 && viewModel.StartCommand.CanExecute(null), "Adding a valid target should enable monitoring.");
    await ThrowsAsync<InvalidOperationException>(() => viewModel.AddTargetAsync(target));

    var reopenedStore = new SqliteEventStore(database);
    var reopened = new DashboardViewModel(new ProbeScheduler([]), reopenedStore,
        new IncidentStoreCoordinator(reopenedStore, new IncidentCorrelator()), new IncidentDiagnosticQueue(),
        NullLogger<DashboardViewModel>.Instance);
    await reopened.InitializeAsync();
    Check(reopened.TargetCount == 1 && reopened.Targets[0].Name == target.Name,
        "Target configuration should survive reopening the dashboard.");
    Check(reopened.RemoveTargetCommand.CanExecute(reopened.Targets[0]), "Configured targets should be removable while stopped.");
    Check(reopened.ProbeIntervalSeconds == 5 && reopened.ProbeTimeoutSeconds == 2, "Dashboard defaults are invalid.");

    var source = new DesktopFixtureInventory();
    var topology = new TopologyViewModel(new NetworkInventoryService(source),
        new SubnetDiscoveryService(source, new IcmpProbe()), reopenedStore);
    await topology.InitializeAsync();
    Check(topology.Adapters.Count == 1 && topology.Routes.Count == 1 && topology.Neighbors.Count == 1,
        "Topology inventory should show local adapter, route, and neighbor fixtures.");
    Check(topology.SelectedAdapter?.Id == "desktop-lan" && topology.ScanCidrText == "192.168.77.0/24",
        "Topology should select the local adapter and suggest only its IPv4 scope.");
    Check(!topology.ScanCommand.CanExecute(null), "Discovery should stay disabled until the operator confirms authorization.");
    topology.UserAuthorizedScan = true;
    Check(topology.ScanCommand.CanExecute(null), "Explicit authorization should enable bounded local discovery.");
    var router = new DeviceProfile("manual-router", "Gateway", "gateway", IsManuallyAdded: true);
    var accessPoint = new DeviceProfile("manual-ap", "Hall access point", "access-point", ParentId: router.Id,
        TopologySegment: "MoCA", IsManuallyAdded: true);
    await topology.SaveDeviceAsync(router);
    await topology.SaveDeviceAsync(accessPoint);
    Check(topology.DeviceProfiles.Count == 2, "Manual topology devices were not added to the graph model.");
    await ThrowsAsync<ArgumentException>(() => topology.SaveDeviceAsync(router with { ParentId = accessPoint.Id }));
    Check((await reopenedStore.GetDevicesAsync()).Count == 2, "Topology records should persist to the local database.");

    var diagnosticQueue = new IncidentDiagnosticQueue(1);
    var diagnosticIncident = new IncidentRecord(Guid.NewGuid(),
        new IncidentCandidate(IncidentSegment.DnsPath, .6, ["agent"], ["resolver"],
            [new IncidentEvidence("Fixture DNS timeout", "test", DateTimeOffset.UtcNow, true)], [],
            DateTimeOffset.UtcNow.AddSeconds(-1), DateTimeOffset.UtcNow, true), IncidentState.Open, DateTimeOffset.UtcNow);
    var diagnosticWorker = new IncidentDiagnosticWorker(diagnosticQueue, [new FixtureDiagnosticProvider()],
        reopenedStore, NullLogger<IncidentDiagnosticWorker>.Instance);
    await diagnosticWorker.StartAsync(CancellationToken.None);
    Check(diagnosticQueue.TryEnqueue(new IncidentDiagnosticRequest(diagnosticIncident, [])), "Incident diagnostics were not accepted by the worker queue.");
    for (var attempt = 0; attempt < 20 && (await reopenedStore.GetDiagnosticsForIncidentAsync(diagnosticIncident.Id)).Count == 0; attempt++)
        await Task.Delay(50);
    await diagnosticWorker.StopAsync(CancellationToken.None);
    var persisted = await reopenedStore.GetDiagnosticsForIncidentAsync(diagnosticIncident.Id);
    Check(persisted.Count == 1 && persisted[0].Kind == "fixture", "The background worker did not persist its diagnostic result.");
    reopened.SelectedIncidentRow = new IncidentRow(diagnosticIncident);
    await reopened.RefreshSelectedDiagnosticsAsync();
    Check(reopened.SelectedDiagnostics.Count == 1, "The incident view-model did not load persisted diagnostics.");
    Console.WriteLine("PASS desktop dashboard target configuration, local topology, and restart");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAIL desktop view-model checks: {ex}");
    return 1;
}
finally
{
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
}
return 0;

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class DesktopFixtureInventory : INetworkInventorySource
{
    public IReadOnlyList<NetworkAdapterSnapshot> GetAdapters() =>
    [new NetworkAdapterSnapshot("desktop-lan", "Desk LAN", "Test fixture", "Ethernet", "Up", null,
        [new InterfaceAddress("192.168.77.20", 24)], ["192.168.77.1"], ["192.168.77.1"])];
    public Task<InventoryReadResult<RouteSnapshot>> GetRoutesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InventoryReadResult<RouteSnapshot>([new RouteSnapshot("0.0.0.0/0", "192.168.77.1", "desktop-lan", 10)]));
    public Task<InventoryReadResult<NeighborSnapshot>> GetNeighborsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InventoryReadResult<NeighborSnapshot>([new NeighborSnapshot("192.168.77.1", null, "reachable", "desktop-lan")]));
}

sealed class FixtureDiagnosticProvider : IDiagnosticProvider
{
    public string Kind => "fixture";
    public Task<DiagnosticRecord> ExecuteAsync(IncidentDiagnosticRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new DiagnosticRecord(Guid.NewGuid(), request.Incident.Id, Kind, DateTimeOffset.UtcNow,
            "desktop test provider", "{\"status\":\"captured\"}"));
}
