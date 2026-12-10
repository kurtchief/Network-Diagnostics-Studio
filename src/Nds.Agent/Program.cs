using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Nds.Core;
using Nds.Probes;
using Nds.Storage;

namespace Nds.Agent;

public static class Program
{
    private const string ServerAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            PrintUsage();
            return 0;
        }
        try
        {
            var options = ParseOptions(args.Skip(1));
            return args[0].ToLowerInvariant() switch
            {
                "init-agent" => await InitializeAgentAsync(options).ConfigureAwait(false),
                "run-agent" => await RunAgentAsync(options).ConfigureAwait(false),
                "serve-controller" => await ServeControllerAsync(options).ConfigureAwait(false),
                "trust-agent" => await TrustAgentAsync(options).ConfigureAwait(false),
                _ => throw new ArgumentException($"Unknown command '{args[0]}'.")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Network Diagnostics Studio Agent: {ex.Message}");
            return 2;
        }
    }

    private static async Task<int> InitializeAgentAsync(IReadOnlyDictionary<string, string> options)
    {
        var commonData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetworkDiagnosticsStudio");
        var configPath = Path.GetFullPath(Get(options, "config", Path.Combine(commonData, "agent.json")));
        var databasePath = Path.GetFullPath(Get(options, "database", Path.Combine(commonData, "agent.db")));
        var configuration = new AgentConfiguration(Guid.NewGuid().ToString("D"),
            Get(options, "name", Environment.MachineName), GetRequired(options, "controller"), databasePath,
            GetRequired(options, "client-cert-thumbprint"), Get(options, "certificate-store", "LocalMachine"),
            [], new ProbeOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2)), 100_000,
            Get(options, "connection-type", "wired"), Get(options, "access-point-id", string.Empty),
            Get(options, "topology-segment", string.Empty));
        if (new Uri(configuration.ControllerUrl).Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("The controller URL must use HTTPS.");
        await AgentConfigurationFiles.WriteTemplateAsync(configuration, configPath).ConfigureAwait(false);
        Console.WriteLine($"Agent configuration written to {configPath}");
        Console.WriteLine($"Agent ID: {configuration.AgentId}");
        Console.WriteLine("Add authorized probe targets to the configuration before starting the service. Private keys stay in the Windows certificate store.");
        return 0;
    }

    private static async Task<int> RunAgentAsync(IReadOnlyDictionary<string, string> options)
    {
        var configPath = Path.GetFullPath(GetRequired(options, "config"));
        var configuration = await AgentConfigurationFiles.ReadAsync(configPath).ConfigureAwait(false);
        var runtime = configuration.ToRuntimeOptions();
        var store = new SqliteEventStore(runtime.DatabasePath);
        await store.InitializeAsync().ConfigureAwait(false);
        using var host = Host.CreateDefaultBuilder([])
            .UseWindowsService(service => service.ServiceName = "Network Diagnostics Studio Agent")
            .ConfigureServices(services =>
            {
                services.AddSingleton(runtime);
                services.AddSingleton(store);
                services.AddSingleton<IProbe, IcmpProbe>();
                services.AddSingleton<IProbe, DnsProbe>();
                services.AddSingleton<IProbe, TcpProbe>();
                services.AddSingleton<IProbe, HttpsProbe>();
                services.AddSingleton<IProbeScheduler, ProbeScheduler>();
                services.AddSingleton<HttpClient>(_ => AgentHttpClientFactory.Create(runtime));
                services.AddSingleton<IAgentBatchTransport>(provider => new HttpAgentBatchTransport(
                    provider.GetRequiredService<HttpClient>(), runtime.ControllerUri));
                services.AddSingleton<AgentOutboxPump>();
                services.AddHostedService<AgentMonitoringWorker>();
                services.AddHostedService<AgentSyncWorker>();
            }).Build();
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ServeControllerAsync(IReadOnlyDictionary<string, string> options)
    {
        var bindAddress = IPAddress.Parse(Get(options, "bind", "0.0.0.0"));
        var port = int.Parse(Get(options, "port", "8443"), CultureInfo.InvariantCulture);
        var databasePath = Path.GetFullPath(GetRequired(options, "database"));
        var location = Enum.Parse<StoreLocation>(Get(options, "certificate-store", "LocalMachine"), ignoreCase: true);
        using var certificate = CertificateThumbprints.FindPrivateCertificate(GetRequired(options, "server-cert-thumbprint"),
            location, ServerAuthenticationOid);
        var store = new SqliteEventStore(databasePath);
        var application = await AgentControllerServer.StartAsync(new AgentControllerHostOptions(bindAddress, port, certificate), store)
            .ConfigureAwait(false);
        Console.WriteLine($"Controller is listening on HTTPS {bindAddress}:{port} with mutual TLS. Press Ctrl+C to stop.");
        await application.WaitForShutdownAsync().ConfigureAwait(false);
        await application.DisposeAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> TrustAgentAsync(IReadOnlyDictionary<string, string> options)
    {
        var databasePath = Path.GetFullPath(GetRequired(options, "database"));
        var thumbprint = CertificateThumbprints.Normalize(GetRequired(options, "client-cert-thumbprint"));
        var store = new SqliteEventStore(databasePath);
        await store.InitializeAsync().ConfigureAwait(false);
        var agent = new AgentRecord(GetRequired(options, "id"), GetRequired(options, "name"), thumbprint,
            null, null, "trusted", Get(options, "connection-type", "wired"),
            Get(options, "access-point-id", string.Empty), Get(options, "topology-segment", string.Empty));
        await store.SaveAgentAsync(agent).ConfigureAwait(false);
        Console.WriteLine($"Trusted agent {agent.Id}. The controller will accept telemetry only when its certificate and agent ID match this record.");
        return 0;
    }

    private static Dictionary<string, string> ParseOptions(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var enumerator = args.GetEnumerator();
        while (enumerator.MoveNext())
        {
            var key = enumerator.Current;
            if (!key.StartsWith("--", StringComparison.Ordinal) || !enumerator.MoveNext())
                throw new ArgumentException("Options must use --name value pairs.");
            if (!result.TryAdd(key[2..], enumerator.Current)) throw new ArgumentException($"Option {key} was specified more than once.");
        }
        return result;
    }

    private static string GetRequired(IReadOnlyDictionary<string, string> options, string key) =>
        options.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Required option --{key} is missing.");

    private static string Get(IReadOnlyDictionary<string, string> options, string key, string defaultValue) =>
        options.TryGetValue(key, out var value) ? value : defaultValue;

    private static void PrintUsage()
    {
        Console.WriteLine("Network Diagnostics Studio Agent");
        Console.WriteLine("  init-agent --controller https://controller.example:8443 --client-cert-thumbprint <thumbprint> [--name <name>] [--connection-type wired|wifi] [--access-point-id <id>] [--topology-segment <segment>] [--config <path>] [--database <path>] [--certificate-store CurrentUser|LocalMachine]");
        Console.WriteLine("  run-agent --config <path>                         Runs as a console process or Windows service");
        Console.WriteLine("  serve-controller --database <path> --server-cert-thumbprint <thumbprint> [--bind <IP>] [--port 8443] [--certificate-store CurrentUser|LocalMachine]");
        Console.WriteLine("  trust-agent --database <path> --id <agent-id> --name <name> --client-cert-thumbprint <thumbprint> [--connection-type wired|wifi] [--access-point-id <id>] [--topology-segment <segment>]");
    }
}
