using System.Windows;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Nds.Core;
using Nds.Desktop;
using Nds.Diagnostics;
using Nds.Integrations;
using Nds.Probes;
using Nds.Storage;

namespace Nds.Desktop;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var databasePath = ResolveDatabasePath(e.Args);
            _host = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddDebug();
                })
                .ConfigureServices(services =>
                {
                    services.AddSingleton(new SqliteEventStore(databasePath));
                    services.AddSingleton<IEventStore>(provider => provider.GetRequiredService<SqliteEventStore>());
                    services.AddSingleton<IncidentAnalyzer>();
                    services.AddSingleton<IncidentCorrelator>();
                    services.AddSingleton<IncidentStoreCoordinator>();
                    services.AddSingleton<IInventoryCommandRunner, BoundedInventoryCommandRunner>();
                    services.AddSingleton<INetworkInventorySource>(provider => new SystemNetworkInventorySource(
                        provider.GetRequiredService<IInventoryCommandRunner>()));
                    services.AddSingleton<NetworkInventoryService>();
                    services.AddSingleton<IncidentDiagnosticQueue>();
                    services.AddSingleton<IWifiSnapshotProvider>(provider => OperatingSystem.IsWindows()
                        ? new WindowsNetshWifiSnapshotProvider(provider.GetRequiredService<IInventoryCommandRunner>())
                        : new UnsupportedWifiSnapshotProvider());
                    services.AddSingleton<IPortConnectionProbe, TcpPortConnectionProbe>();
                    services.AddSingleton<AuthorizedPortScanner>();
                    services.AddSingleton<IExternalToolRunner, BoundedExternalToolRunner>();
                    services.AddSingleton<Iperf3Client>();
                    services.AddSingleton<IPacketCaptureEnvironment, SystemPacketCaptureEnvironment>();
                    services.AddSingleton<PktmonPacketCaptureService>();
                    services.AddSingleton<IDiagnosticProvider, NetworkSnapshotDiagnosticProvider>();
                    services.AddSingleton<ITraceRouteExecutor, PingTtlTraceRouteExecutor>();
                    services.AddSingleton<IDiagnosticProvider, TraceRouteDiagnosticProvider>();
                    services.AddSingleton<IDnsComparisonLookup, UdpDnsComparisonLookup>();
                    services.AddSingleton<IDiagnosticProvider, DnsComparisonDiagnosticProvider>();
                    services.AddSingleton<IcmpProbe>();
                    services.AddSingleton<SubnetDiscoveryService>(provider => new SubnetDiscoveryService(
                        provider.GetRequiredService<INetworkInventorySource>(), provider.GetRequiredService<IcmpProbe>()));
                    services.AddSingleton<IProbe>(provider => provider.GetRequiredService<IcmpProbe>());
                    services.AddSingleton<IProbe, DnsProbe>();
                    services.AddSingleton<IProbe, TcpProbe>();
                    services.AddSingleton<IProbe, HttpsProbe>();
                    services.AddSingleton<IProbeScheduler, ProbeScheduler>();
                    services.AddSingleton<IUniFiCredentialStore, WindowsUniFiCredentialStore>();
                    services.AddSingleton<DashboardViewModel>();
                    services.AddSingleton<TopologyViewModel>();
                    services.AddSingleton<MainWindow>();
                    services.AddHostedService<IncidentDiagnosticWorker>();
                }).Build();
            await _host.StartAsync();
            var window = _host.Services.GetRequiredService<MainWindow>();
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Network Diagnostics Studio could not start.\n\n{ex.Message}",
                "Startup error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_host is not null)
        {
            try { await _host.StopAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            _host.Dispose();
        }
        base.OnExit(e);
    }

    private static string ResolveDatabasePath(string[] arguments)
    {
        for (var index = 0; index < arguments.Length - 1; index++)
            if (string.Equals(arguments[index], "--db", StringComparison.OrdinalIgnoreCase))
                return Path.GetFullPath(arguments[index + 1]);
        var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localData, "NetworkDiagnosticsStudio", "studio.db");
    }
}
