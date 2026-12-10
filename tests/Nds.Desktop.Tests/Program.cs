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
    var viewModel = new DashboardViewModel(new ProbeScheduler([]), store, coordinator,
        NullLogger<DashboardViewModel>.Instance);
    await viewModel.InitializeAsync();
    Check(viewModel.TargetCount == 0, "A new dashboard should start without unconfigured network targets.");
    Check(!viewModel.StartCommand.CanExecute(null), "Monitoring must be disabled before a target is configured.");

    var target = new MonitorTarget("desktop-test-dns", "Local resolver", ProbeKind.Dns, "localhost", TargetRole.DnsResolver);
    await viewModel.AddTargetAsync(target);
    Check(viewModel.TargetCount == 1 && viewModel.StartCommand.CanExecute(null), "Adding a valid target should enable monitoring.");
    await ThrowsAsync<InvalidOperationException>(() => viewModel.AddTargetAsync(target));

    var reopenedStore = new SqliteEventStore(database);
    var reopened = new DashboardViewModel(new ProbeScheduler([]), reopenedStore,
        new IncidentStoreCoordinator(reopenedStore, new IncidentCorrelator()), NullLogger<DashboardViewModel>.Instance);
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
