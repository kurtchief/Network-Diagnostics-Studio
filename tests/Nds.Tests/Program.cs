using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.Versioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Nds.Agent;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Integrations;
using Nds.Probes;
using Nds.Storage;

var tests = new (string Name, Func<Task> Run)[]
{
    ("target validation", TargetValidation),
    ("DNS success and name error", DnsResults),
    ("TCP loopback success", TcpLoopbackSuccess),
    ("probe timeout", ProbeTimeout),
    ("HTTPS connection error", HttpsConnectionError),
    ("UniFi local Network API fixtures, pagination, and read-only calls", UniFiApiFixtures),
    ("UniFi authentication, unsupported endpoint, and throttling errors", UniFiApiErrors),
    ("UniFi configuration rejects insecure or unbounded options", UniFiOptionsValidation),
    ("UniFi request spacing is enforced", UniFiRequestSpacing),
    ("HT-EM4 capability checks are local, read-only, and authentication-free", HitronManagementFixtures),
    ("HT-EM4 capability checks enforce bounds and cancellation", HitronManagementBounds),
    ("scheduler cancellation and fault isolation", SchedulerCancellation),
    ("SQLite persistence, migration, restart, retention, and backup", StorageRoundTrip),
    ("agent telemetry batch validation rejects malformed data", AgentBatchValidation),
    ("agent configuration uses editable named probe kinds", AgentConfigurationRoundTrip),
    ("agent outbox survives controller downtime and replays over mutually authenticated TLS", DistributedAgentSync),
    ("agent monitoring atomically batches samples and flushes on shutdown", AgentMonitoringOutbox),
    ("legacy device schema migration and topology storage", DeviceSchemaMigration),
    ("SQLite lock timeout is bounded", StorageLockBehavior),
    ("network inventory parsers and graceful warnings", NetworkInventoryFixtures),
    ("authorized subnet discovery bounds and local scope", BoundedSubnetDiscovery),
    ("vendor dataset and topology validation", VendorAndTopologyValidation),
    ("bounded incident diagnostics queue", DiagnosticQueueBounds),
    ("traceroute and Wi-Fi diagnostic fixtures", DiagnosticProviderFixtures),
    ("advanced tools enforce opt-in, local scope, rate, runtime and graceful fallback", AdvancedNetworkToolFixtures),
    ("explicit DNS resolver comparison over loopback", DnsComparisonFixture),
    ("incident CSV, JSON, HTML, and PDF exports", IncidentReportExports),
    ("incident scenarios, dedupe, recovery, and context", IncidentScenarios),
    ("incident state survives coordinator restart", IncidentCoordinatorRestart)
};

var failures = new List<string>();
foreach (var test in tests)
{
    try { await test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception ex) { failures.Add(test.Name); Console.Error.WriteLine($"FAIL {test.Name}: {ex}"); }
}
Console.WriteLine($"{tests.Length - failures.Count}/{tests.Length} checks passed.");
return failures.Count == 0 ? 0 : 1;

static Task TargetValidation()
{
    Throws<ArgumentOutOfRangeException>(() => new MonitorTarget("x", "bad tcp", ProbeKind.Tcp, "localhost").Validate());
    Throws<ArgumentException>(() => new MonitorTarget("x", "bad https", ProbeKind.Https, "host").Validate());
    Throws<ArgumentOutOfRangeException>(() => new ProbeOptions(TimeSpan.Zero, TimeSpan.FromSeconds(1)).Validate());
    return Task.CompletedTask;
}

static async Task UniFiApiFixtures()
{
    const string siteId = "9de4a6e6-8d6b-4ab1-9f83-10c73e390c56";
    const string apiKey = "fixture-key-not-a-real-secret";
    using var handler = new FixtureHttpMessageHandler(
        JsonResponse(HttpStatusCode.OK, "{\"applicationVersion\":\"11.0.97\"}"),
        JsonResponse(HttpStatusCode.OK, "{\"count\":1,\"data\":[{\"id\":\"" + siteId + "\",\"name\":\"Home\",\"internalReference\":\"local\"}],\"limit\":1,\"offset\":0,\"totalCount\":1}"),
        JsonResponse(HttpStatusCode.OK, "{\"count\":1,\"data\":[{\"id\":\"device-a\",\"name\":\"Fixture gateway\",\"state\":\"ONLINE\",\"model\":\"Fixture model\",\"firmwareVersion\":\"fixture-version\",\"ipAddress\":\"192.0.2.1\",\"macAddress\":\"00:11:22:33:44:55\",\"supported\":true}],\"limit\":1,\"offset\":0,\"totalCount\":2}"),
        JsonResponse(HttpStatusCode.OK, "{\"count\":1,\"data\":[{\"id\":\"device-b\",\"name\":\"Access point\",\"state\":\"ONLINE\",\"model\":\"Fixture AP\",\"supported\":true}],\"limit\":1,\"offset\":1,\"totalCount\":2}"),
        JsonResponse(HttpStatusCode.OK, "{\"count\":1,\"data\":[{\"id\":\"client-a\",\"name\":\"Laptop\",\"type\":\"WIRELESS\",\"ipAddress\":\"192.0.2.20\",\"macAddress\":\"00:11:22:33:44:66\",\"connectedAt\":\"2026-12-10T12:00:00Z\"}],\"limit\":1,\"offset\":0,\"totalCount\":1}"),
        JsonResponse(HttpStatusCode.OK, "{\"count\":1,\"data\":[{\"id\":\"wan-a\",\"name\":\"Primary WAN\"}],\"limit\":1,\"offset\":0,\"totalCount\":1}"));
    var options = new UniFiNetworkOptions(new Uri("https://console.example/"), PageSize: 1,
        MaximumItems: 2, MinimumRequestSpacing: TimeSpan.Zero);
    using var client = new UniFiNetworkClient(options, apiKey, handler);

    var (application, sites) = await client.TestConnectionAsync();
    Equal("11.0.97", application.NetworkVersion);
    Equal(1, sites.Count);
    Equal("Home", sites[0].Name);
    var devices = await client.GetAdoptedDevicesAsync(siteId);
    Equal(2, devices.Count);
    Equal("ONLINE", devices[0].State);
    var clients = await client.GetConnectedClientsAsync(siteId);
    Equal("Laptop", clients[0].Name);
    var wans = await client.GetWanInterfacesAsync(siteId);
    Equal("Primary WAN", wans[0].Name);

    Equal(6, handler.Requests.Count);
    True(handler.Requests.All(request => request.Method == HttpMethod.Get), "The UniFi connector issued a non-GET request.");
    True(handler.Requests.All(request => request.ApiKey == apiKey), "The API key was not attached to each documented read request.");
    Equal("/proxy/network/integration/v1/info", handler.Requests[0].Uri!.AbsolutePath);
    Equal("/proxy/network/integration/v1/sites", handler.Requests[1].Uri!.AbsolutePath);
    Equal("?offset=0&limit=1", handler.Requests[2].Uri!.Query);
    Equal("/proxy/network/integration/v1/sites/" + siteId + "/devices", handler.Requests[2].Uri!.AbsolutePath);
}

static async Task UniFiApiErrors()
{
    var cases = new (HttpStatusCode Status, UniFiFailureKind Kind)[]
    {
        (HttpStatusCode.Unauthorized, UniFiFailureKind.Unauthorized),
        (HttpStatusCode.Forbidden, UniFiFailureKind.Forbidden),
        (HttpStatusCode.NotFound, UniFiFailureKind.Unsupported),
        (HttpStatusCode.TooManyRequests, UniFiFailureKind.Throttled),
        (HttpStatusCode.Redirect, UniFiFailureKind.Unsupported)
    };

    foreach (var item in cases)
    {
        using var handler = new FixtureHttpMessageHandler(new HttpResponseMessage(item.Status));
        using var client = new UniFiNetworkClient(
            new UniFiNetworkOptions(new Uri("https://console.example/"), MinimumRequestSpacing: TimeSpan.Zero),
            "private-fixture-key", handler);
        var error = await CaptureAsync<UniFiApiException>(() => client.GetSitesAsync());
        Equal(item.Kind, error.Kind);
        True(!error.Message.Contains("private-fixture-key", StringComparison.Ordinal), "The API key appeared in an error message.");
        Equal(1, handler.Requests.Count);
    }

    using var missingKeyHandler = new FixtureHttpMessageHandler();
    using var missingKeyClient = new UniFiNetworkClient(
        new UniFiNetworkOptions(new Uri("https://console.example/"), MinimumRequestSpacing: TimeSpan.Zero), null,
        missingKeyHandler);
    var missingKeyError = await CaptureAsync<UniFiApiException>(() => missingKeyClient.GetSitesAsync());
    Equal(UniFiFailureKind.MissingCredential, missingKeyError.Kind);
    Equal(0, missingKeyHandler.Requests.Count);

    using var boundedHandler = new FixtureHttpMessageHandler(
        JsonResponse(HttpStatusCode.OK, "{\"data\":[{\"id\":\"a\",\"name\":\"A\"},{\"id\":\"b\",\"name\":\"B\"}],\"totalCount\":99}"),
        JsonResponse(HttpStatusCode.OK, "{\"data\":[{\"id\":\"c\",\"name\":\"C\"}],\"totalCount\":99}"));
    using var boundedClient = new UniFiNetworkClient(
        new UniFiNetworkOptions(new Uri("https://console.example/"), PageSize: 2, MaximumItems: 3,
            MinimumRequestSpacing: TimeSpan.Zero), "fixture-key", boundedHandler);
    var boundedSites = await boundedClient.GetSitesAsync();
    Equal(3, boundedSites.Count);
    Equal(2, boundedHandler.Requests.Count);
    Equal("?offset=2&limit=1", boundedHandler.Requests[1].Uri!.Query);

    using var emptyPageHandler = new FixtureHttpMessageHandler(JsonResponse(HttpStatusCode.OK,
        "{\"count\":0,\"data\":[],\"limit\":100,\"offset\":0,\"totalCount\":1}"));
    using var emptyPageClient = new UniFiNetworkClient(
        new UniFiNetworkOptions(new Uri("https://console.example/"), MinimumRequestSpacing: TimeSpan.Zero),
        "fixture-key", emptyPageHandler);
    Equal(0, (await emptyPageClient.GetSitesAsync()).Count);
    Equal(1, emptyPageHandler.Requests.Count);
}

static Task UniFiOptionsValidation()
{
    Throws<ArgumentException>(() => new UniFiNetworkOptions(new Uri("http://console.example/")).Validate());
    Throws<ArgumentException>(() => new UniFiNetworkOptions(new Uri("https://user:pass@console.example/")).Validate());
    Throws<ArgumentException>(() => new UniFiNetworkOptions(new Uri("https://console.example/proxy/network/")).Validate());
    Throws<ArgumentOutOfRangeException>(() => new UniFiNetworkOptions(new Uri("https://console.example/"), PageSize: 201).Validate());
    using var handler = new FixtureHttpMessageHandler();
    using var client = new UniFiNetworkClient(new UniFiNetworkOptions(new Uri("https://console.example/")), "fixture-key", handler);
    Throws<ArgumentException>(() => client.GetAdoptedDevicesAsync("not-a-guid"));
    Equal(0, handler.Requests.Count);
    return Task.CompletedTask;
}

static async Task UniFiRequestSpacing()
{
    var page = "{\"count\":1,\"data\":[{\"id\":\"9de4a6e6-8d6b-4ab1-9f83-10c73e390c56\",\"name\":\"Fixture site\"}],\"totalCount\":1}";
    using var handler = new FixtureHttpMessageHandler(
        JsonResponse(HttpStatusCode.OK, page), JsonResponse(HttpStatusCode.OK, page));…13103 tokens truncated…

    var jsonPath = Path.Combine(folder, "report.json");
    var csvPath = Path.Combine(folder, "report.csv");
    var htmlPath = Path.Combine(folder, "report.html");
    var pdfPath = Path.Combine(folder, "report.pdf");
    await IncidentReportExporter.ExportJsonAsync(document, jsonPath);
    await IncidentReportExporter.ExportCsvAsync(document, csvPath);
    await IncidentReportExporter.ExportHtmlAsync(document, htmlPath);
    await IncidentReportExporter.ExportPdfAsync(document, pdfPath);
    var json = await File.ReadAllTextAsync(jsonPath);
    var roundTrip = JsonSerializer.Deserialize<IncidentReportDocument>(json,
        new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("JSON export did not deserialize.");
    Equal(incident.Id, roundTrip.Incident.Id);
    Equal(IncidentSegment.WanOrUpstream, roundTrip.Incident.Analysis.Segment);
    Equal(1, roundTrip.Diagnostics.Count);
    var csv = await File.ReadAllTextAsync(csvPath);
    True(csv.StartsWith("record_type,timestamp_utc,incident_id", StringComparison.Ordinal), "CSV export is missing its field header.");
    True(csv.Contains("during", StringComparison.Ordinal) && csv.Contains("dns_comparison", StringComparison.Ordinal),
        "CSV export omitted sample or diagnostic rows.");
    True(csv.Contains("\"' =1+1\"", StringComparison.Ordinal),
        "CSV output must neutralize spreadsheet formulas even when the source value begins with whitespace.");
    var html = await File.ReadAllTextAsync(htmlPath);
    True(html.Contains("SIMULATED SCENARIO", StringComparison.Ordinal) && html.Contains("<svg", StringComparison.Ordinal),
        "HTML report must label simulation and include the topology snapshot.");
    True(html.Contains("&lt;script&gt;", StringComparison.Ordinal) && !html.Contains("<script>alert", StringComparison.Ordinal),
        "HTML must encode device data before rendering.");
    var pdf = Encoding.ASCII.GetString(await File.ReadAllBytesAsync(pdfPath));
    True(pdf.StartsWith("%PDF-1.4", StringComparison.Ordinal) && pdf.Contains("xref", StringComparison.Ordinal)
        && pdf.EndsWith("%%EOF\n", StringComparison.Ordinal), "PDF export structure is incomplete.");
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

static IncidentRecord CreateFixtureIncident()
{
    var now = DateTimeOffset.UtcNow;
    var target = new MonitorTarget("public-a", "Public A", ProbeKind.Icmp, "203.0.113.10", TargetRole.PublicIp);
    var before = ProbeSample.Create(target, "agent-fixture", now.AddSeconds(-10), true, 12, isSimulated: true);
    var during = ProbeSample.Create(target, "agent-fixture", now, false, errorCode: "timeout", errorMessage: "fixture miss", isSimulated: true);
    var after = ProbeSample.Create(target, "agent-fixture", now.AddSeconds(10), true, 15, isSimulated: true);
    var candidate = new IncidentCandidate(IncidentSegment.WanOrUpstream, .68, ["agent-fixture"],
        ["public-a", "public-b", "public-c"],
        [new IncidentEvidence("Gateway was healthy while two public targets failed.", "fixture", now, true)],
        ["A gateway ping cannot prove WAN health."], now.AddSeconds(-3), now, true);
    return new IncidentRecord(Guid.NewGuid(), candidate, IncidentState.Resolved, now.AddSeconds(-3), now.AddSeconds(10),
        [new IncidentSampleSnapshot(before, IncidentSamplePhase.Before), new IncidentSampleSnapshot(during, IncidentSamplePhase.During),
            new IncidentSampleSnapshot(after, IncidentSamplePhase.After)]);
}

static async Task StorageLockBehavior()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-lock-tests", Guid.NewGuid().ToString("N"));
    var database = Path.Combine(folder, "locked.db");
    var store = new SqliteEventStore(database, TimeSpan.FromMilliseconds(150));
    await store.InitializeAsync();
    var sample = ProbeSample.Create(new MonitorTarget("t", "target", ProbeKind.Icmp, "192.0.2.1", TargetRole.PublicIp),
        "agent", DateTimeOffset.UtcNow, true);
    await using (var blocker = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = database, Mode = SqliteOpenMode.ReadWrite
    }.ToString()))
    {
        await blocker.OpenAsync();
        await using (var command = blocker.CreateCommand()) { command.CommandText = "BEGIN IMMEDIATE;"; await command.ExecuteNonQueryAsync(); }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await ThrowsAsync<SqliteException>(() => store.SaveSampleAsync(sample));
        True(clock.Elapsed >= TimeSpan.FromMilliseconds(100) && clock.Elapsed < TimeSpan.FromSeconds(3),
            $"SQLite lock wait was not bounded as configured ({clock.Elapsed}).");
        await using (var command = blocker.CreateCommand()) { command.CommandText = "ROLLBACK;"; await command.ExecuteNonQueryAsync(); }
    }
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

static Task IncidentScenarios()
{
    var analyzer = new IncidentAnalyzer();
    var now = DateTimeOffset.UtcNow;
    ProbeSample S(string agent, string id, TargetRole role, bool ok, DateTimeOffset? at = null,
        string? segment = null, bool simulated = true) => new(Guid.NewGuid(), agent, id, id, ProbeKind.Icmp, role,
            at ?? now, ok, ok ? 4 : null, ok ? null : "timeout", ok ? null : "missed", simulated, segment);

    // Wired agent has a healthy path while a MoCA-backhauled wireless agent fails.
    var wifiWindow = new[] { S("wired", "gw", TargetRole.Gateway, true), S("wired", "ip", TargetRole.PublicIp, true),
        S("wifi-moca", "gw", TargetRole.Gateway, false, segment: "MoCA backhaul"), S("wifi-moca", "ip", TargetRole.PublicIp, false, segment: "MoCA backhaul") };
    var wifi = analyzer.Analyze(wifiWindow, [new AgentProfile("wired", "Wired", "wired"),
        new AgentProfile("wifi-moca", "Remote AP client", "wifi", "ap-1", "MoCA backhaul")]);
    Equal(IncidentSegment.MocaBackhaulOrAccessPoint, wifi?.Segment);
    True(wifi!.Confidence < .7, "A single-agent Wi-Fi hypothesis should remain uncertain.");

    var wanWindow = new[] { S("a", "gw", TargetRole.Gateway, true), S("a", "ip1", TargetRole.PublicIp, false),
        S("a", "ip2", TargetRole.PublicIp, false), S("a", "https", TargetRole.HttpsService, false) };
    Equal(IncidentSegment.WanOrUpstream, analyzer.Analyze(wanWindow)?.Segment);
    Equal(IncidentSegment.DnsPath, analyzer.Analyze([S("a", "ip", TargetRole.PublicIp, true),
        S("a", "dns", TargetRole.DnsResolver, false)])?.Segment);
    var gatewayWindow = new[] { S("a", "gw", TargetRole.Gateway, false), S("a", "ip1", TargetRole.PublicIp, false),
        S("a", "ip2", TargetRole.PublicIp, false), S("b", "gw", TargetRole.Gateway, false),
        S("b", "ip1", TargetRole.PublicIp, false), S("b", "ip2", TargetRole.PublicIp, false) };
    var gateway = analyzer.Analyze(gatewayWindow,
        [new AgentProfile("a", "Wired monitor A", "wired"), new AgentProfile("b", "Wired monitor B", "wired")]);
    Equal(IncidentSegment.GatewayOrLan, gateway?.Segment);
    True(gateway!.ContraryEvidence.Count > 0, "Gateway result lacks uncertainty evidence.");
    Equal(2, gateway.ImpactedAgents.Count);
    True(gateway.ImpactedTargets.Contains("gw") && gateway.ImpactedTargets.Contains("ip1")
        && gateway.ImpactedTargets.Contains("ip2"), "Gateway/LAN incidents must list every failed target in the window.");
    Equal(IncidentSegment.ExternalEndpoint, analyzer.Analyze([S("a", "ext-a", TargetRole.ExternalEndpoint, false),
        S("a", "ext-b", TargetRole.ExternalEndpoint, true)])?.Segment);
    True(analyzer.Analyze([S("a", "ext-a", TargetRole.ExternalEndpoint, false)]) is null,
        "One failed probe must not create a network-wide incident.");

    var correlator = new IncidentCorrelator(options: new IncidentCorrelationOptions(TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
    var start = now.AddMinutes(-1);
    ProbeSample At(string id, TargetRole role, bool ok, int seconds) => S("wired", id, role, ok, start.AddSeconds(seconds));
    correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 0), At("ip1", TargetRole.PublicIp, true, 0)]);
    var first = correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 5), At("ip1", TargetRole.PublicIp, false, 5),
        At("ip2", TargetRole.PublicIp, false, 5)]);
    True(first is not null && first.State == IncidentState.Open, "Correlated failure did not open an incident.");
    var second = correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 10), At("ip1", TargetRole.PublicIp, false, 10),
        At("ip2", TargetRole.PublicIp, false, 10)]);
    Equal(first!.Id, second!.Id);
    Equal(1, correlator.Incidents.Count);
    correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 15), At("ip1", TargetRole.PublicIp, true, 15),
        At("ip2", TargetRole.PublicIp, true, 15)]);
    correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 20), At("ip1", TargetRole.PublicIp, true, 20),
        At("ip2", TargetRole.PublicIp, true, 20)]);
    var resolved = correlator.Incidents.Single();
    Equal(IncidentState.Resolved, resolved.State);
    True(resolved.Analysis.Duration > TimeSpan.Zero && resolved.ResolvedUtc is not null, "Incident duration/end is missing.");
    True(resolved.Analysis.ImpactedAgents.Contains("wired") && resolved.Analysis.ImpactedTargets.Contains("ip1")
        && resolved.Analysis.ImpactedTargets.Contains("ip2"), "Incident impact metadata is incomplete.");
    True(resolved.Analysis.Confidence is > 0 and <= 1 && resolved.Analysis.Evidence.Count > 0
        && resolved.Analysis.ContraryEvidence.Count > 0 && resolved.Analysis.IsSimulated,
        "Incident confidence, source evidence, contrary evidence, or simulation label is missing.");
    var snapshots = resolved.ContextSnapshots ?? throw new InvalidOperationException("Incident snapshots are missing.");
    True(snapshots.Any(s => s.Phase == IncidentSamplePhase.Before)
        && snapshots.Any(s => s.Phase == IncidentSamplePhase.During)
        && snapshots.Any(s => s.Phase == IncidentSamplePhase.After), "Before/during/after context was not retained.");

    var reopened = correlator.ObserveWindow([At("gw", TargetRole.Gateway, true, 30), At("ip1", TargetRole.PublicIp, false, 30),
        At("ip2", TargetRole.PublicIp, false, 30)]);
    Equal(first.Id, reopened!.Id); // recurrence inside the deduplication window remains one incident
    return Task.CompletedTask;
}

static async Task IncidentCoordinatorRestart()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-restart-tests", Guid.NewGuid().ToString("N"));
    var database = Path.Combine(folder, "restart.db");
    var start = DateTimeOffset.UtcNow;
    ProbeSample Sample(string target, TargetRole role, bool ok, int seconds) =>
        new(Guid.NewGuid(), "wired", target, target, ProbeKind.Icmp, role, start.AddSeconds(seconds), ok,
            ok ? 3 : null, ok ? null : "timeout", ok ? null : "failed", false);
    var firstStore = new SqliteEventStore(database);
    var firstCoordinator = new IncidentStoreCoordinator(firstStore, new IncidentCorrelator());
    await firstCoordinator.InitializeAsync();
    await firstCoordinator.IngestWindowAsync([Sample("gw", TargetRole.Gateway, true, 0),
        Sample("ip1", TargetRole.PublicIp, false, 0), Sample("ip2", TargetRole.PublicIp, false, 0)]);
    var open = (await firstStore.GetIncidentsAsync()).Single();
    Equal(IncidentState.Open, open.State);

    var restartedStore = new SqliteEventStore(database);
    var restartedCoordinator = new IncidentStoreCoordinator(restartedStore, new IncidentCorrelator());
    await restartedCoordinator.InitializeAsync();
    var repeated = await restartedCoordinator.IngestWindowAsync([Sample("gw", TargetRole.Gateway, true, 5),
        Sample("ip1", TargetRole.PublicIp, false, 5), Sample("ip2", TargetRole.PublicIp, false, 5)]);
    Equal(open.Id, repeated!.Id);
    await restartedCoordinator.IngestWindowAsync([Sample("gw", TargetRole.Gateway, true, 10),
        Sample("ip1", TargetRole.PublicIp, true, 10), Sample("ip2", TargetRole.PublicIp, true, 10)]);
    await restartedCoordinator.IngestWindowAsync([Sample("gw", TargetRole.Gateway, true, 15),
        Sample("ip1", TargetRole.PublicIp, true, 15), Sample("ip2", TargetRole.PublicIp, true, 15)]);
    Equal(IncidentState.Resolved, (await restartedStore.GetIncidentsAsync()).Single().State);
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

static void True(bool condition, string message = "Assertion failed.") { if (!condition) throw new InvalidOperationException(message); }
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new InvalidOperationException($"Expected '{expected}', got '{actual}'.");
}
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected exception {typeof(T).Name}.");
}
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected exception {typeof(T).Name}.");
}

sealed class FixtureHttpMessageHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = new(responses);

    public List<RecordedHttpRequest> Requests { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var apiKey = request.Headers.TryGetValues("X-API-KEY", out var values) ? values.Single() : null;
        Requests.Add(new RecordedHttpRequest(request.Method, request.RequestUri, apiKey, request.Headers.Authorization is not null,
            DateTimeOffset.UtcNow));
        return Task.FromResult(_responses.Count > 0
            ? _responses.Dequeue()
            : throw new InvalidOperationException("No HTTP fixture response was queued."));
    }
}

sealed record RecordedHttpRequest(HttpMethod Method, Uri? Uri, string? ApiKey, bool HasAuthorization, DateTimeOffset SentAtUtc);

sealed class SlowHttpMessageHandler : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Unreachable fixture continuation.");
    }
}

sealed class SlowProbe : TimedProbe
{
    public override ProbeKind Kind => ProbeKind.Dns;
    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return ProbeResult.Success(0);
    }
}
sealed class ThrowingProbe : IProbe
{
    public ProbeKind Kind => ProbeKind.Dns;
    public Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("fixture probe exception");
}

sealed class FixtureInventory(string? routeWarning = null, string? neighborWarning = null) : INetworkInventorySource
{
    public IReadOnlyList<NetworkAdapterSnapshot> GetAdapters() =>
    [
        new NetworkAdapterSnapshot("lan-fixture", "Fixture LAN", "Loopback test adapter", "Ethernet", "Up", "00:11:22:33:44:55",
            [new InterfaceAddress("192.168.42.2", 24)], ["192.168.42.1"], ["192.168.42.1"])
    ];
    public Task<InventoryReadResult<RouteSnapshot>> GetRoutesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InventoryReadResult<RouteSnapshot>([], routeWarning));
    public Task<InventoryReadResult<NeighborSnapshot>> GetNeighborsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InventoryReadResult<NeighborSnapshot>(
            [new NeighborSnapshot("192.168.42.1", "AA:BB:CC:DD:EE:FF", "reachable", "lan-fixture")], neighborWarning));
}

sealed class RecordingIcmpProbe(Func<string, bool> success) : IProbe
{
    private int _requestCount;
    private int _inFlight;
    private int _maxConcurrent;
    public ProbeKind Kind => ProbeKind.Icmp;
    public int RequestCount => _requestCount;
    public int MaxConcurrent => _maxConcurrent;

    public async Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);
        var active = Interlocked.Increment(ref _inFlight);
        int observed;
        do
        {
            observed = _maxConcurrent;
            if (active <= observed) break;
        } while (Interlocked.CompareExchange(ref _maxConcurrent, active, observed) != observed);
        try
        {
            await Task.Delay(15, cancellationToken);
            return success(target.Host) ? ProbeResult.Success(1.5) : ProbeResult.Failure("timeout", "fixture host did not respond");
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }
}

sealed class FixtureReverseDnsResolver(string? hostName) : IReverseDnsResolver
{
    public Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellationToken) => Task.FromResult(hostName);
}

sealed class FixtureTraceRouteExecutor : ITraceRouteExecutor
{
    public List<string> Destinations { get; } = [];
    public Task<TraceRouteResult> TraceAsync(string destination, int maximumHops, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        Destinations.Add(destination);
        return Task.FromResult(new TraceRouteResult(destination, [new TraceRouteHop(1, "192.0.2.1", "TtlExpired", 1.0)]));
    }
}

sealed class SlowDiscoveryProbe : IProbe
{
    public ProbeKind Kind => ProbeKind.Icmp;
    public async Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return ProbeResult.Success(0);
    }
}

sealed class TestCertificateLease(X509Certificate2 certificate, Action? cleanup) : IDisposable
{
    private bool _disposed;
    public X509Certificate2 Certificate { get; } = certificate;

    public static TestCertificateLease Create(string subject, string usageOid, bool includeLocalhost = false)
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsCertificate(subject, usageOid, includeLocalhost);
        using var rsa = RSA.Create(2048);
        return new TestCertificateLease(CreateCertificate(rsa, subject, usageOid, includeLocalhost), null);
    }

    [SupportedOSPlatform("windows")]
    private static TestCertificateLease CreateWindowsCertificate(string subject, string usageOid, bool includeLocalhost)
    {
        var keyName = "NdsTest-" + Guid.NewGuid().ToString("N");
        var key = CngKey.Create(CngAlgorithm.Rsa, keyName, new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
            KeyCreationOptions = CngKeyCreationOptions.None,
            ExportPolicy = CngExportPolicies.AllowExport
        });
        try
        {
            using var rsa = new RSACng(key);
            var certificate = CreateCertificate(rsa, subject, usageOid, includeLocalhost);
            return new TestCertificateLease(certificate, () => DeleteWindowsKey(keyName));
        }
        catch
        {
            DeleteWindowsKey(keyName);
            throw;
        }
        finally { key.Dispose(); }
    }

    [SupportedOSPlatform("windows")]
    private static void DeleteWindowsKey(string keyName)
    {
        using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
        key.Delete();
    }

    private static X509Certificate2 CreateCertificate(RSA rsa, string subject, string usageOid, bool includeLocalhost)
    {
        var request = new CertificateRequest($"CN={subject}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        var usages = new OidCollection();
        usages.Add(new Oid(usageOid));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, critical: true));
        if (includeLocalhost)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            request.CertificateExtensions.Add(names.Build());
        }
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Certificate.Dispose();
        cleanup?.Invoke();
    }
}

sealed class FixturePortConnectionProbe(Func<string, int, bool> isOpen) : IPortConnectionProbe
{
    private int _callCount;
    public int CallCount => Volatile.Read(ref _callCount);

    public Task<bool> IsOpenAsync(IPAddress address, int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _callCount);
        return Task.FromResult(isOpen(address.ToString(), port));
    }
}

sealed class FixtureExternalToolRunner(ExternalToolExecution result) : IExternalToolRunner
{
    public string Executable { get; private set; } = string.Empty;
    public IReadOnlyList<string> Arguments { get; private set; } = [];

    public Task<ExternalToolExecution> RunAsync(string executable, IReadOnlyList<string> arguments,
        TimeSpan maximumRuntime, int maximumOutputCharacters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Executable = executable;
        Arguments = arguments.ToArray();
        return Task.FromResult(result);
    }
}

sealed class FixtureWifiSnapshotProvider(WifiInterfaceSnapshot result) : IWifiSnapshotProvider
{
    public Task<WifiInterfaceSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(result);
    }
}

sealed class FixturePacketCaptureEnvironment(bool isWindows, bool isElevated, string? toolPath) : IPacketCaptureEnvironment
{
    public bool IsWindows { get; } = isWindows;
    public bool IsElevated { get; } = isElevated;
    public string? FindPktmon() => toolPath;
}

sealed class FixturePktmonRunner(string statusOutput, bool createOutputFile = false, Action? onStart = null) : IExternalToolRunner
{
    public List<string[]> Calls { get; } = [];

    public Task<ExternalToolExecution> RunAsync(string executable, IReadOnlyList<string> arguments,
        TimeSpan maximumRuntime, int maximumOutputCharacters, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var args = arguments.ToArray();
        Calls.Add(args);
        if (args[0] == "status")
            return Task.FromResult(new ExternalToolExecution(true, 0, statusOutput, string.Empty));
        if (args[0] == "start" && createOutputFile)
        {
            var fileNameIndex = Array.IndexOf(args, "--file-name");
            if (fileNameIndex >= 0 && fileNameIndex + 1 < args.Length)
                File.WriteAllBytes(args[fileNameIndex + 1], []);
            onStart?.Invoke();
        }
        return Task.FromResult(new ExternalToolExecution(true, 0, string.Empty, string.Empty));
    }
}
