using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nds.Core;
using Nds.Desktop;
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
    Console.WriteLine("PASS desktop dashboard target configuration and restart");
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
