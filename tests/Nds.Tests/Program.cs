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
        JsonResponse(HttpStatusCode.OK, page), JsonResponse(HttpStatusCode.OK, page));
    using var client = new UniFiNetworkClient(new UniFiNetworkOptions(new Uri("https://console.example/")), "fixture-key", handler);

    await client.GetSitesAsync();
    await client.GetSitesAsync();

    True(handler.Requests[1].SentAtUtc - handler.Requests[0].SentAtUtc >= TimeSpan.FromMilliseconds(200),
        "The local UniFi request throttle did not enforce its configured spacing.");
}

static async Task HitronManagementFixtures()
{
    using var pageHandler = new FixtureHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("<html><title>HT-EM4 Device Status</title><body>Status</body></html>", Encoding.UTF8, "text/html")
    });
    using var pageClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/")), pageHandler);
    var page = await pageClient.CheckAvailabilityAsync();
    Equal(HitronManagementState.ManagementPageDetected, page.State);
    True(pageHandler.Requests.Single().Method == HttpMethod.Get, "The capability check must use GET only.");
    Equal("/", pageHandler.Requests.Single().Uri!.AbsolutePath);
    True(!pageHandler.Requests.Single().HasAuthorization, "The capability check must never send credentials.");

    using var authResponse = new HttpResponseMessage(HttpStatusCode.Unauthorized);
    authResponse.Headers.WwwAuthenticate.Add(new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", "realm=Hitron"));
    using var authHandler = new FixtureHttpMessageHandler(authResponse);
    using var authClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/")), authHandler);
    var auth = await authClient.CheckAvailabilityAsync();
    Equal(HitronManagementState.AuthenticationRequired, auth.State);
    Equal("Basic", auth.AuthenticationScheme);
    True(!authHandler.Requests.Single().HasAuthorization, "An authentication challenge must not trigger a credential retry.");

    using var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
    redirect.Headers.Location = new Uri("https://example.com/collect");
    using var redirectHandler = new FixtureHttpMessageHandler(redirect);
    using var redirectClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/")), redirectHandler);
    Equal(HitronManagementState.RedirectNotFollowed, (await redirectClient.CheckAvailabilityAsync()).State);
    Equal(1, redirectHandler.Requests.Count);

    using var otherPageHandler = new FixtureHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("<html><title>Unrelated</title></html>", Encoding.UTF8, "text/html")
    });
    using var otherPageClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/")), otherPageHandler);
    Equal(HitronManagementState.UnsupportedResponse, (await otherPageClient.CheckAvailabilityAsync()).State);

    var fallbackDns = await new DnsProbe().ExecuteAsync(
        new MonitorTarget("fallback-dns", "Loopback resolver", ProbeKind.Dns, "localhost"),
        TimeSpan.FromSeconds(3), CancellationToken.None);
    True(fallbackDns.Succeeded, "Unavailable MoCA management telemetry must not prevent generic DNS monitoring.");
}

static async Task HitronManagementBounds()
{
    Throws<ArgumentException>(() => new HitronManagementOptions(new Uri("https://example.com/")).Validate());
    Throws<ArgumentException>(() => new HitronManagementOptions(new Uri("http://user:pass@192.168.0.64/")).Validate());
    Throws<ArgumentException>(() => new HitronManagementOptions(new Uri("http://192.168.0.64/admin")).Validate());
    Throws<ArgumentOutOfRangeException>(() => new HitronManagementOptions(
        new Uri("http://192.168.0.64/"), TimeSpan.FromSeconds(11)).Validate());

    using var oversizedHandler = new FixtureHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new StringContent("<html>HT-EM4" + new string('x', 256 * 1024) + "</html>", Encoding.UTF8, "text/html")
    });
    using var oversizedClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/")), oversizedHandler);
    Equal(HitronManagementState.ResponseTooLarge, (await oversizedClient.CheckAvailabilityAsync()).State);

    using var slowHandler = new SlowHttpMessageHandler();
    using var slowClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/"), TimeSpan.FromMilliseconds(100)), slowHandler);
    Equal(HitronManagementState.Timeout, (await slowClient.CheckAvailabilityAsync()).State);

    using var canceledHandler = new SlowHttpMessageHandler();
    using var canceledClient = new HitronManagementClient(
        new HitronManagementOptions(new Uri("http://192.168.0.64/"), TimeSpan.FromSeconds(2)), canceledHandler);
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(25));
    await ThrowsAsync<OperationCanceledException>(() => canceledClient.CheckAvailabilityAsync(cancellation.Token));
}

static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) => new(statusCode)
{
    Content = new StringContent(json, Encoding.UTF8, "application/json")
};

static async Task<TException> CaptureAsync<TException>(Func<Task> action) where TException : Exception
{
    try { await action(); }
    catch (TException exception) { return exception; }
    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

static async Task DnsResults()
{
    var probe = new DnsProbe();
    var ok = await probe.ExecuteAsync(new MonitorTarget("dns-ok", "loopback", ProbeKind.Dns, "localhost"),
        TimeSpan.FromSeconds(3), CancellationToken.None);
    True(ok.Succeeded, $"localhost DNS failed: {ok.ErrorMessage}");
    var error = await probe.ExecuteAsync(new MonitorTarget("dns-error", "invalid", ProbeKind.Dns, "invalid host name!"),
        TimeSpan.FromSeconds(3), CancellationToken.None);
    True(!error.Succeeded, "Invalid DNS name unexpectedly succeeded.");
}

static async Task TcpLoopbackSuccess()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var accept = listener.AcceptTcpClientAsync();
    var result = await new TcpProbe().ExecuteAsync(new MonitorTarget("tcp-local", "test listener", ProbeKind.Tcp,
        IPAddress.Loopback.ToString(), TargetRole.LocalDevice, port), TimeSpan.FromSeconds(2), CancellationToken.None);
    True(result.Succeeded, result.ErrorMessage ?? "TCP loopback connect failed.");
    using var accepted = await accept.WaitAsync(TimeSpan.FromSeconds(2));
}

static async Task ProbeTimeout()
{
    var result = await new SlowProbe().ExecuteAsync(new MonitorTarget("slow", "slow", ProbeKind.Dns, "localhost"),
        TimeSpan.FromMilliseconds(30), CancellationToken.None);
    True(!result.Succeeded && result.ErrorCode == "timeout", $"Expected timeout, got {result.ErrorCode}.");
}

static async Task HttpsConnectionError()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    var result = await new HttpsProbe().ExecuteAsync(new MonitorTarget("https-error", "closed local port", ProbeKind.Https,
        IPAddress.Loopback.ToString(), TargetRole.HttpsService, Uri: new Uri($"https://127.0.0.1:{port}/")),
        TimeSpan.FromSeconds(2), CancellationToken.None);
    True(!result.Succeeded, "Request to a closed local port unexpectedly succeeded.");
}

static async Task SchedulerCancellation()
{
    using var source = new CancellationTokenSource();
    var scheduler = new ProbeScheduler([new ThrowingProbe()]);
    var target = new MonitorTarget("throw", "throwing probe", ProbeKind.Dns, "localhost");
    await using var enumerator = scheduler.RunAsync([target], new ProbeOptions(TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(1)), "agent-test", source.Token).GetAsyncEnumerator();
    True(await enumerator.MoveNextAsync(), "Scheduler returned no fault sample.");
    Equal("probe_exception", enumerator.Current.ErrorCode);
    source.Cancel();
    await ThrowsAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
}

static async Task StorageRoundTrip()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-tests", Guid.NewGuid().ToString("N"));
    var database = Path.Combine(folder, "studio.db");
    var timestamp = DateTimeOffset.UtcNow;
    var target = new MonitorTarget("public-1", "Public route", ProbeKind.Icmp, "203.0.113.1", TargetRole.PublicIp);
    var sample = ProbeSample.Create(target, "agent-a", timestamp, false, 120, "timeout", "fixture", true);
    var analysis = new IncidentCandidate(IncidentSegment.WanOrUpstream, .7, ["agent-a"], ["Public route"],
        [new IncidentEvidence("two probes timed out", "test", timestamp, true)], ["ICMP can be filtered"], timestamp, timestamp, true);
    var context = new[] { new IncidentSampleSnapshot(sample, IncidentSamplePhase.During) };
    var incident = new IncidentRecord(Guid.NewGuid(), analysis, IncidentState.Open, timestamp, ContextSnapshots: context);
    var store = new SqliteEventStore(database);
    await store.InitializeAsync();
    await store.SaveSampleAsync(sample);
    await store.SaveSampleAsync(sample); // replay is idempotent
    var oldSample = ProbeSample.Create(target, "agent-a", timestamp.AddDays(-60), true, 10);
    await store.SaveSampleAsync(oldSample);
    await store.SaveIncidentAsync(incident);
    await store.SaveDeviceAsync(new DeviceProfile("device-a", "Manual AP", "access-point", TopologySegment: "MoCA",
        IsManuallyAdded: true, IpAddress: "192.168.1.2", MacAddress: "aabbccddeeff", Manufacturer: "User dataset", ConnectionType: "wired"));
    await store.SaveAgentAsync(new AgentRecord("agent-a", "wired monitor", null, timestamp, 12.5, "online"));
    await store.SaveDiagnosticAsync(new DiagnosticRecord(Guid.NewGuid(), incident.Id, "route", timestamp, "test", "{}"));
    await store.SaveConfigurationAsync("monitoring", "{\"enabled\":true}");
    var queueId = Guid.NewGuid();
    await store.EnqueueAgentBatchAsync(queueId, timestamp, "{\"samples\":[]}");
    Equal(1, (await store.GetPendingAgentBatchesAsync()).Count);
    await store.MarkAgentBatchDeliveredAsync(queueId);
    Equal(0, (await store.GetPendingAgentBatchesAsync()).Count);

    await store.ApplyRetentionAsync(timestamp, RetentionPolicy.Default);
    var backupPath = Path.Combine(folder, "backup.db");
    await store.CreateBackupAsync(backupPath);
    var restarted = new SqliteEventStore(database);
    await restarted.InitializeAsync();
    var samples = await restarted.GetSamplesAsync(timestamp.AddMinutes(-1), timestamp.AddMinutes(1));
    Equal(1, samples.Count);
    Equal(sample.Id, samples[0].Id);
    True(samples[0].IsSimulated, "Simulation label was lost in storage.");
    var incidents = await restarted.GetIncidentsAsync();
    Equal(1, incidents.Count);
    Equal(IncidentSegment.WanOrUpstream, incidents[0].Analysis.Segment);
    Equal(IncidentSamplePhase.During, incidents[0].ContextSnapshots![0].Phase);
    True(File.Exists(backupPath), "Database backup was not created.");
    var devices = await restarted.GetDevicesAsync();
    Equal(1, devices.Count);
    Equal("AA:BB:CC:DD:EE:FF", devices[0].MacAddress);
    Equal("User dataset", devices[0].Manufacturer);
    Equal("Manual", devices[0].SourceLabel);
    await restarted.PruneSamplesAsync(timestamp.AddSeconds(1));
    Equal(0, (await restarted.GetSamplesAsync(timestamp.AddMinutes(-1), timestamp.AddMinutes(1))).Count);
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

static Task AgentBatchValidation()
{
    var sample = ProbeSample.Create(new MonitorTarget("gateway", "Gateway", ProbeKind.Icmp, "gateway", TargetRole.Gateway),
        "agent-validation", DateTimeOffset.UtcNow, true, 1.5);
    var batch = new AgentSyncBatch(Guid.NewGuid(), "agent-validation", DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, null, [sample]);
    Equal(batch, batch.Validate());
    Throws<ArgumentException>(() => (batch with { BatchId = Guid.Empty }).Validate());
    Throws<ArgumentException>(() => (batch with { Samples = [sample with { AgentId = "other" }] }).Validate());
    Throws<ArgumentException>(() => (batch with { Samples = [sample with { LatencyMs = double.NaN }] }).Validate());
    Throws<ArgumentOutOfRangeException>(() => (batch with { ClockSkewMs = double.PositiveInfinity }).Validate());
    return Task.CompletedTask;
}

static async Task AgentConfigurationRoundTrip()
{
    var folder = Path.Combine(Path.GetTempPath(), "NdsAgentConfigTests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, "agent.json");
    try
    {
        var configuration = new AgentConfiguration("agent-config", "Fixture agent", "https://controller.invalid:8443",
            Path.Combine(folder, "agent.db"), new string('A', 40), "CurrentUser",
            [new MonitorTarget("gateway", "Gateway", ProbeKind.Icmp, "192.0.2.1", TargetRole.Gateway)],
            new ProbeOptions(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(2)));
        await AgentConfigurationFiles.WriteTemplateAsync(configuration, path);
        var json = await File.ReadAllTextAsync(path);
        True(json.Contains("\"icmp\"", StringComparison.Ordinal), "Agent configuration should use named, readable enum values.");
        var loaded = await AgentConfigurationFiles.ReadAsync(path);
        Equal(ProbeKind.Icmp, loaded.Targets!.Single().Kind);
        Equal(TargetRole.Gateway, loaded.Targets!.Single().Role);
    }
    finally
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}

static async Task DistributedAgentSync()
{
    const string clientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    const string serverAuthenticationOid = "1.3.6.1.5.5.7.3.1";
    var folder = Path.Combine(Path.GetTempPath(), "nds-agent-sync", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var controllerStore = new SqliteEventStore(Path.Combine(folder, "controller.db"));
    var agentAStore = new SqliteEventStore(Path.Combine(folder, "agent-a.db"));
    var agentBStore = new SqliteEventStore(Path.Combine(folder, "agent-b.db"));
    await controllerStore.InitializeAsync();
    await agentAStore.InitializeAsync();
    await agentBStore.InitializeAsync();
    using var serverCertificateLease = TestCertificateLease.Create("localhost", serverAuthenticationOid, includeLocalhost: true);
    using var certificateALease = TestCertificateLease.Create("NDS Agent A", clientAuthenticationOid);
    using var certificateBLease = TestCertificateLease.Create("NDS Agent B", clientAuthenticationOid);
    var serverCertificate = serverCertificateLease.Certificate;
    var certificateA = certificateALease.Certificate;
    var certificateB = certificateBLease.Certificate;
    await controllerStore.SaveAgentAsync(new AgentRecord("agent-a", "Wired agent", certificateA.Thumbprint,
        null, null, "TRUSTED", "wired"));
    await controllerStore.SaveAgentAsync(new AgentRecord("agent-b", "MoCA AP monitor", certificateB.Thumbprint,
        null, null, "trusted", "wifi", "ap-1", "MoCA backhaul"));
    var observationAt = DateTimeOffset.UtcNow.AddMinutes(-3);
    var sampleA = ProbeSample.Create(new MonitorTarget("gateway", "Gateway", ProbeKind.Icmp, "192.0.2.1", TargetRole.Gateway),
        "agent-a", observationAt, true, 1.2);
    var sampleA2 = ProbeSample.Create(new MonitorTarget("public", "Public IP", ProbeKind.Icmp, "198.51.100.1", TargetRole.PublicIp),
        "agent-a", observationAt.AddMilliseconds(20), true, 12);
    var sampleB = ProbeSample.Create(new MonitorTarget("gateway", "Gateway", ProbeKind.Icmp, "192.0.2.1", TargetRole.Gateway),
        "agent-b", observationAt.AddMilliseconds(30), false, errorCode: "timeout");
    var sampleB2 = ProbeSample.Create(new MonitorTarget("public", "Public IP", ProbeKind.Icmp, "198.51.100.1", TargetRole.PublicIp),
        "agent-b", observationAt.AddMilliseconds(40), false, errorCode: "timeout");
    var batchAId = await agentAStore.SaveAgentSamplesAndEnqueueAsync([sampleA, sampleA2]);
    var batchBId = await agentBStore.SaveAgentSamplesAndEnqueueAsync([sampleB, sampleB2]);
    var offlinePort = ReserveLoopbackPort();
    var controllerUri = new Uri($"https://127.0.0.1:{offlinePort}/");
    var serverCertificateSeen = false;
    using var httpA = CreateAgentHttpClient(certificateA, serverCertificate, seen => serverCertificateSeen |= seen);
    using var httpB = CreateAgentHttpClient(certificateB, serverCertificate, seen => serverCertificateSeen |= seen);
    var transportA = new HttpAgentBatchTransport(httpA, controllerUri);
    var transportB = new HttpAgentBatchTransport(httpB, controllerUri);
    var pumpA = new AgentOutboxPump(agentAStore, transportA, "agent-a", NullLogger<AgentOutboxPump>.Instance);
    var pumpB = new AgentOutboxPump(agentBStore, transportB, "agent-b", NullLogger<AgentOutboxPump>.Instance);
    WebApplication? application = null;
    try
    {
        // The controller is offline. Upload failures back off while each agent keeps its SQLite outbox.
        Equal(0, await pumpA.FlushPendingAsync());
        Equal(0, await pumpB.FlushPendingAsync());
        Equal(1, await agentAStore.GetAgentOutboxCountAsync());
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        var restartedAgentAStore = new SqliteEventStore(agentAStore.DatabasePath);
        var restartedAgentBStore = new SqliteEventStore(agentBStore.DatabasePath);
        await restartedAgentAStore.InitializeAsync();
        await restartedAgentBStore.InitializeAsync();
        Equal(1, (await restartedAgentAStore.GetPendingAgentBatchesAsync()).Count);
        Equal(1, (await restartedAgentBStore.GetPendingAgentBatchesAsync()).Count);
        var originalOutboxA = (await restartedAgentAStore.GetPendingAgentBatchesAsync()).Single();
        var originalBatchA = JsonSerializer.Deserialize<AgentOutboxBatch>(originalOutboxA.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("Agent outbox batch did not deserialize.");

        // Controller becomes available. Both certificates authenticate independently and replay exactly once.
        var clientCertificateSeen = false;
        application = await AgentControllerServer.StartForTestsAsync(
            new AgentControllerHostOptions(IPAddress.Loopback, offlinePort, serverCertificate), controllerStore,
            (certificate, _, _) =>
            {
                clientCertificateSeen = certificate is not null;
                return certificate is not null
                    && (certificate.Thumbprint == certificateA.Thumbprint || certificate.Thumbprint == certificateB.Thumbprint);
            });
        var restartedPumpA = new AgentOutboxPump(restartedAgentAStore, transportA, "agent-a", NullLogger<AgentOutboxPump>.Instance);
        var restartedPumpB = new AgentOutboxPump(restartedAgentBStore, transportB, "agent-b", NullLogger<AgentOutboxPump>.Instance);
        await restartedPumpA.InitializeClockSkewAsync();
        await restartedPumpB.InitializeClockSkewAsync();
        AgentSyncAcknowledgement directAck;
        try
        {
            directAck = await transportA.SendAsync(new AgentSyncBatch(originalBatchA.BatchId, "agent-a",
                originalBatchA.CreatedUtc, DateTimeOffset.UtcNow, null, originalBatchA.Samples));
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException($"TLS replay failed; client saw the controller certificate: {serverCertificateSeen}; controller received a client certificate: {clientCertificateSeen}.", ex);
        }
        True(directAck.Accepted, "The mutually authenticated TLS controller did not accept an enrolled agent batch.");
        Equal(1, await restartedPumpA.FlushPendingAsync());
        Equal(1, await restartedPumpB.FlushPendingAsync());
        Equal(0, (await restartedAgentAStore.GetPendingAgentBatchesAsync()).Count);
        Equal(0, (await restartedAgentBStore.GetPendingAgentBatchesAsync()).Count);
        var initialSamples = await controllerStore.GetSamplesAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Equal(4, initialSamples.Count);
        True(initialSamples.Any(sample => sample.Id == sampleA.Id && sample.AgentId == "agent-a"), "Agent A telemetry was not replayed.");
        True(initialSamples.Any(sample => sample.Id == sampleB.Id && sample.AgentId == "agent-b"), "Agent B telemetry was not replayed.");
        var synchronizedAgents = await controllerStore.GetAgentsAsync();
        Equal(2, synchronizedAgents.Count(agent => agent.LastSeenUtc is not null && agent.Status == "connected"));
        var correlated = (await controllerStore.GetIncidentsAsync()).Single();
        Equal(IncidentSegment.MocaBackhaulOrAccessPoint, correlated.Analysis.Segment);

        // Replaying an acknowledged batch is idempotent; a certificate cannot claim a different enrolled ID.
        var duplicateAck = await transportA.SendAsync(new AgentSyncBatch(originalBatchA.BatchId, "agent-a",
            originalBatchA.CreatedUtc, DateTimeOffset.UtcNow, null, originalBatchA.Samples));
        True(duplicateAck.Accepted && duplicateAck.Duplicate, "The controller did not acknowledge a duplicate batch idempotently.");
        Equal(4, (await controllerStore.GetSamplesAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1))).Count);
        var spoofed = new AgentSyncBatch(Guid.NewGuid(), "agent-b", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null,
            [sampleB with { Id = Guid.NewGuid() }]);
        HttpRequestException? spoofError = null;
        try { await transportA.SendAsync(spoofed); }
        catch (HttpRequestException ex) { spoofError = ex; }
        Equal(HttpStatusCode.Forbidden, spoofError?.StatusCode);

        var futureReportedAt = DateTimeOffset.UtcNow.AddMinutes(2);
        var skewedSample = sampleA with { Id = Guid.NewGuid(), TimestampUtc = futureReportedAt };
        var skewedBatch = new AgentSyncBatch(Guid.NewGuid(), "agent-a", futureReportedAt, futureReportedAt,
            120_000, [skewedSample]);
        var skewAck = await transportA.SendAsync(skewedBatch);
        True(skewAck.Accepted, "A valid skew-aligned sample batch was rejected.");
        var aligned = (await controllerStore.GetSamplesAsync(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1)))
            .Single(sample => sample.Id == skewedSample.Id);
        Equal(futureReportedAt, aligned.AgentReportedTimestampUtc);
        True(Math.Abs((aligned.TimestampUtc - DateTimeOffset.UtcNow).TotalSeconds) < 10,
            "Controller did not align agent telemetry using its reported clock skew.");
        True(Math.Abs(double.Parse(await restartedAgentAStore.GetConfigurationAsync("agent.clock-skew-ms.v1.agent-a") ?? "0",
            System.Globalization.CultureInfo.InvariantCulture)) < 5000,
            "Agent did not persist the round-trip clock offset estimate for restart recovery.");
    }
    finally
    {
        if (application is not null)
        {
            await application.StopAsync();
            await application.DisposeAsync();
        }
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    static HttpClient CreateAgentHttpClient(X509Certificate2 clientCertificate, X509Certificate2 serverCertificate,
        Action<bool> onServerCertificateSeen)
    {
        var handler = new HttpClientHandler
        {
            ClientCertificateOptions = ClientCertificateOption.Manual,
            UseProxy = false,
            CheckCertificateRevocationList = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
            {
                onServerCertificateSeen(certificate is not null);
                return certificate?.Thumbprint == serverCertificate.Thumbprint;
            }
        };
        handler.ClientCertificates.Add(clientCertificate);
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }

    static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

static async Task AgentMonitoringOutbox()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-agent-worker", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var store = new SqliteEventStore(Path.Combine(folder, "agent.db"));
    await store.InitializeAsync();
    var target = new MonitorTarget("worker-target", "Worker target", ProbeKind.Icmp, "127.0.0.1", TargetRole.Gateway);
    var options = new AgentRuntimeOptions("worker-agent", "Worker fixture", new Uri("https://127.0.0.1:8443/"),
        store.DatabasePath, new string('A', 40), System.Security.Cryptography.X509Certificates.StoreLocation.CurrentUser,
        [target], new ProbeOptions(TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(1), MaxConcurrency: 1), 10);
    var worker = new AgentMonitoringWorker(options, new ProbeScheduler([new RecordingIcmpProbe(_ => true)]),
        store, NullLogger<AgentMonitoringWorker>.Instance);
    try
    {
        await worker.StartAsync(CancellationToken.None);
        await Task.Delay(250);
        await worker.StopAsync(CancellationToken.None);
        var samples = await store.GetRecentSamplesAsync(100);
        True(samples.Count > 0 && samples.All(sample => sample.AgentId == options.AgentId),
            "Agent monitor did not save samples to its local database before shutdown.");
        Equal(1, await store.GetAgentOutboxCountAsync());
        var queued = (await store.GetPendingAgentBatchesAsync()).Single();
        var batch = JsonSerializer.Deserialize<AgentOutboxBatch>(queued.PayloadJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? throw new InvalidOperationException("Worker outbox did not deserialize.");
        Equal(samples.Count, batch.Samples.Count);
    }
    finally
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}

static async Task DeviceSchemaMigration()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-device-migration", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var database = Path.Combine(folder, "legacy.db");
    await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE telemetry_samples (id TEXT PRIMARY KEY,agent_id TEXT NOT NULL,target_id TEXT NOT NULL,target_name TEXT NOT NULL,probe_kind TEXT NOT NULL,target_role TEXT NOT NULL,timestamp_utc TEXT NOT NULL,succeeded INTEGER NOT NULL,latency_ms REAL NULL,error_code TEXT NULL,error_message TEXT NULL,is_simulated INTEGER NOT NULL DEFAULT 0,topology_segment TEXT NULL);
            CREATE TABLE devices (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, parent_id TEXT NULL, topology_segment TEXT NULL, is_manual INTEGER NOT NULL, updated_utc TEXT NOT NULL);
            INSERT INTO devices VALUES ('legacy-device','Legacy AP','access-point',NULL,'MoCA',0,'2026-01-01T00:00:00Z');
            CREATE TABLE agents (id TEXT PRIMARY KEY,name TEXT NOT NULL,identity_thumbprint TEXT NULL,last_seen_utc TEXT NULL,clock_skew_ms REAL NULL,updated_utc TEXT NOT NULL);
            CREATE TABLE agent_outbox (id TEXT PRIMARY KEY,created_utc TEXT NOT NULL,payload_json TEXT NOT NULL,attempt_count INTEGER NOT NULL DEFAULT 0,next_attempt_utc TEXT NULL,last_error_code TEXT NULL);
            PRAGMA user_version=1;
            """;
        await command.ExecuteNonQueryAsync();
    }
    var store = new SqliteEventStore(database);
    await store.InitializeAsync();
    var preserved = (await store.GetDevicesAsync()).Single();
    Equal("Legacy AP", preserved.Name);
    Equal("MoCA", preserved.TopologySegment);
    Equal("Imported / unknown", preserved.SourceLabel);
    await store.SaveDeviceAsync(new DeviceProfile("ap", "AP", "access-point", IpAddress: "192.168.1.5", MacAddress: "00-11-22-33-44-55"));
    var migrated = (await store.GetDevicesAsync()).Single(device => device.Id == "ap");
    Equal("00:11:22:33:44:55", migrated.MacAddress);
    Equal("192.168.1.5", migrated.IpAddress);
    await store.SaveDeviceAsync(new DeviceProfile("scan", "Found device", "network-device", IpAddress: "192.168.1.6", IsDiscovered: true));
    Equal("Local discovery", (await store.GetDevicesAsync()).Single(device => device.Id == "scan").SourceLabel);
    await store.SaveDeviceAsync(new DeviceProfile("client", "Client", "workstation", ParentId: "ap"));
    await ThrowsAsync<InvalidOperationException>(() => store.DeleteDeviceAsync("ap"));
    True(await store.DeleteDeviceAsync("client"), "Existing device was not deleted.");
    True(await store.DeleteDeviceAsync("ap"), "Parent device was not deleted after its child was removed.");
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
}

static async Task NetworkInventoryFixtures()
{
    var windowsRoutes = "IPv4 Route Table\r\nNetwork Destination        Netmask          Gateway       Interface  Metric\r\n0.0.0.0                    0.0.0.0       192.168.4.1   192.168.4.20    25\r\n192.168.4.0                255.255.255.0 On-link       192.168.4.20   281";
    var routes = SystemNetworkInventorySource.ParseWindowsRoutes(windowsRoutes);
    Equal(2, routes.Count);
    Equal("0.0.0.0/0", routes[0].DestinationPrefix);
    Equal("192.168.4.1", routes[0].NextHop);
    Equal("192.168.4.0/24", routes[1].DestinationPrefix);
    Equal("0.0.0.0", routes[1].NextHop);
    var neighbors = SystemNetworkInventorySource.ParseWindowsNeighbors("Interface: 192.168.4.20 --- 0x7\r\n  Internet Address      Physical Address      Type\r\n  192.168.4.1           aa-bb-cc-dd-ee-ff     dynamic");
    Equal(1, neighbors.Count);
    Equal("AA:BB:CC:DD:EE:FF", neighbors[0].MacAddress);
    var linuxRoutes = SystemNetworkInventorySource.ParseIpRoutes("default via 10.0.0.1 dev eth0 metric 100\n10.0.0.0/24 dev eth0 proto kernel");
    Equal(2, linuxRoutes.Count);
    Equal("eth0", linuxRoutes[0].InterfaceId);
    var inventory = new NetworkInventoryService(new FixtureInventory(
        routeWarning: "Routes unavailable", neighborWarning: "Neighbor cache unavailable"));
    var snapshot = await inventory.CaptureAsync();
    Equal(1, snapshot.Adapters.Count);
    Equal(2, snapshot.Warnings.Count);
}

static async Task BoundedSubnetDiscovery()
{
    var inventory = new FixtureInventory();
    var probe = new RecordingIcmpProbe(address => address.EndsWith(".1", StringComparison.Ordinal));
    var resolver = new FixtureReverseDnsResolver("gateway.local");
    var scanner = new SubnetDiscoveryService(inventory, probe, resolver);
    var discovered = await scanner.ScanAsync(new SubnetScanRequest("lan-fixture", "192.168.42.0/30", UserAuthorized: true,
        MaximumHosts: 8, MaximumConcurrency: 1, Timeout: TimeSpan.FromMilliseconds(300)));
    Equal(2, discovered.Count);
    Equal(2, probe.RequestCount);
    Equal(1, probe.MaxConcurrent);
    True(discovered.Single(host => host.Responded).HostName == "gateway.local", "Reverse DNS fixture was not attached to the responding host.");
    Equal("AA:BB:CC:DD:EE:FF", discovered.Single(host => host.Responded).MacAddress);
    await ThrowsAsync<InvalidOperationException>(() => scanner.ScanAsync(new SubnetScanRequest("lan-fixture", "192.168.42.0/30", UserAuthorized: false)));
    await ThrowsAsync<InvalidOperationException>(() => scanner.ScanAsync(new SubnetScanRequest("lan-fixture", "8.8.8.0/30", UserAuthorized: true)));
    await ThrowsAsync<ArgumentOutOfRangeException>(() => scanner.ScanAsync(new SubnetScanRequest("lan-fixture", "192.168.42.0/23", UserAuthorized: true)));
    Throws<ArgumentOutOfRangeException>(() => new SubnetScanRequest("lan-fixture", "192.168.42.0/24", true, MaximumConcurrency: 33).Validate());
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
    var cancellableScanner = new SubnetDiscoveryService(inventory, new SlowDiscoveryProbe(), resolver);
    await ThrowsAsync<OperationCanceledException>(() => cancellableScanner.ScanAsync(
        new SubnetScanRequest("lan-fixture", "192.168.42.0/30", UserAuthorized: true), cancellation.Token));
}

static async Task VendorAndTopologyValidation()
{
    var path = Path.Combine(Path.GetTempPath(), $"nds-vendors-{Guid.NewGuid():N}.csv");
    await File.WriteAllTextAsync(path, "OUI,Vendor\nAA-BB-CC,Example Networks\n");
    var vendors = await OuiVendorDatabase.LoadCsvAsync(path);
    Equal(1, vendors.Count);
    Equal("Example Networks", vendors.Find("aa:bb:cc:11:22:33"));
    Equal<string?>(null, vendors.Find("00:00:00:00:00:00"));
    await File.WriteAllTextAsync(path, "Registry,Assignment,Organization Name\nMA-L,AA-BB-CC,\"Example Vendor, Inc.\"\n");
    vendors = await OuiVendorDatabase.LoadCsvAsync(path);
    Equal("Example Vendor, Inc.", vendors.Find("AA:BB:CC:11:22:33"));
    File.Delete(path);
    var devices = new[]
    {
        new DeviceProfile("router", "Router", "gateway"),
        new DeviceProfile("ap", "Access point", "access-point", ParentId: "router", MacAddress: "aabbccddeeff")
    };
    Equal(2, TopologyValidator.Validate(devices).Count);
    Throws<ArgumentException>(() => TopologyValidator.Validate([devices[0], devices[1] with { ParentId = "missing" }]));
    Throws<ArgumentException>(() => TopologyValidator.Validate([devices[0] with { ParentId = "ap" }, devices[1] with { ParentId = "router" }]));
    Throws<FormatException>(() => TopologyValidator.Validate([devices[0] with { IpAddress = "not-an-ip" }]));
}

static async Task DiagnosticQueueBounds()
{
    var queue = new IncidentDiagnosticQueue(capacity: 1);
    var incident = CreateFixtureIncident();
    var request = new IncidentDiagnosticRequest(incident, []);
    True(queue.TryEnqueue(request), "The first item should enter an available bounded queue.");
    True(!queue.TryEnqueue(request), "A full bounded queue should reject an additional request without growing.");
    await using var enumerator = queue.ReadAllAsync().GetAsyncEnumerator();
    True(await enumerator.MoveNextAsync(), "The queued incident request was not readable.");
    Equal(incident.Id, enumerator.Current.Incident.Id);
    Equal(0, enumerator.Current.Targets.Count);
    Throws<ArgumentOutOfRangeException>(() => new IncidentDiagnosticQueue(129));
}

static async Task DiagnosticProviderFixtures()
{
    var incident = CreateFixtureIncident();
    var targets = new[]
    {
        new MonitorTarget("public-a", "Public A", ProbeKind.Icmp, "203.0.113.10", TargetRole.PublicIp),
        new MonitorTarget("public-b", "Public B", ProbeKind.Icmp, "203.0.113.20", TargetRole.PublicIp),
        new MonitorTarget("public-c", "Public C", ProbeKind.Icmp, "203.0.113.30", TargetRole.PublicIp)
    };
    var tracer = new FixtureTraceRouteExecutor();
    var traceRecord = await new TraceRouteDiagnosticProvider(tracer).ExecuteAsync(
        new IncidentDiagnosticRequest(incident, targets), CancellationToken.None);
    Equal(2, tracer.Destinations.Count);
    Equal("traceroute", traceRecord.Kind);
    True(traceRecord.PayloadJson.Contains("203.0.113.10", StringComparison.Ordinal), "Traceroute summary omitted the configured target.");

    var wifi = WindowsNetshWifiSnapshotProvider.ParseOutput("    State                   : connected\r\n    SSID                    : Fixture Wi-Fi\r\n    BSSID                   : aa:bb:cc:dd:ee:ff\r\n    Signal                  : 84%\r\n    Channel                 : 149");
    True(wifi.Supported && wifi.Ssid == "Fixture Wi-Fi" && wifi.Bssid == "aa:bb:cc:dd:ee:ff", "Wi-Fi fixture fields were not parsed.");
    Equal(84, wifi.SignalPercent);
    Equal(149, wifi.Channel);
    True(!WindowsNetshWifiSnapshotProvider.ParseOutput(string.Empty).Supported, "An empty Wi-Fi fixture should be marked unavailable.");
    True(!(await new UnsupportedWifiSnapshotProvider().CaptureAsync()).Supported, "Unsupported Wi-Fi platforms must be labeled accurately.");

    var snapshot = await new NetworkSnapshotDiagnosticProvider(new NetworkInventoryService(new FixtureInventory()),
        new UnsupportedWifiSnapshotProvider()).ExecuteAsync(new IncidentDiagnosticRequest(incident, targets), CancellationToken.None);
    Equal("network_snapshot", snapshot.Kind);
    True(snapshot.PayloadJson.Contains("Fixture LAN", StringComparison.Ordinal)
        && snapshot.PayloadJson.Contains("Wi-Fi details are unavailable", StringComparison.Ordinal),
        "Network snapshot should include local inventory and explicit Wi-Fi support state.");
}

static async Task AdvancedNetworkToolFixtures()
{
    var inventory = new FixtureInventory();
    var portProbe = new FixturePortConnectionProbe((address, port) => address == "192.168.42.20" && port == 443);
    var scanner = new AuthorizedPortScanner(inventory, portProbe);
    var scan = await scanner.ScanAsync(new PortScanRequest("lan-fixture", ["192.168.42.20"], [22, 443], true));
    Equal(2, scan.Observations.Count);
    Equal(1, scan.OpenPorts.Count);
    Equal(443, scan.OpenPorts[0].Port);
    Equal(2, portProbe.CallCount);
    await ThrowsAsync<InvalidOperationException>(() => scanner.ScanAsync(
        new PortScanRequest("lan-fixture", ["192.168.42.20"], [443], false)));
    Throws<FormatException>(() => new PortScanRequest("lan-fixture", ["203.0.113.50"], [443], true).Validate());
    await ThrowsAsync<InvalidOperationException>(() => scanner.ScanAsync(
        new PortScanRequest("lan-fixture", ["192.168.43.20"], [443], true)));
    await ThrowsAsync<InvalidOperationException>(() => scanner.ScanAsync(
        new PortScanRequest("lan-fixture", ["192.168.42.2"], [443], true)));
    Throws<ArgumentOutOfRangeException>(() => new PortScanRequest("lan-fixture", ["192.168.42.20"],
        Enumerable.Range(1, 33).ToArray(), true).Validate());
    Throws<ArgumentOutOfRangeException>(() => new PortScanRequest("lan-fixture",
        Enumerable.Range(20, 9).Select(value => $"192.168.42.{value}").ToArray(),
        Enumerable.Range(1, 32).ToArray(), true).Validate());
    Throws<ArgumentOutOfRangeException>(() => new PortScanRequest("lan-fixture", ["192.168.42.20"], [443], true,
        MaximumConcurrency: 9).Validate());
    using (var cancelled = new CancellationTokenSource())
    {
        cancelled.Cancel();
        await ThrowsAsync<OperationCanceledException>(() => scanner.ScanAsync(
            new PortScanRequest("lan-fixture", ["192.168.42.20"], [443], true), cancelled.Token));
    }

    var iperfRunner = new FixtureExternalToolRunner(new ExternalToolExecution(true, 0,
        "{\"end\":{\"sum_sent\":{\"bits_per_second\":25000000},\"sum_received\":{\"bits_per_second\":24000000}}}", string.Empty));
    var iperf = await new Iperf3Client(iperfRunner).RunAsync(new Iperf3Request("iperf-fixture.local",
        DurationSeconds: 3, BitrateLimitMbps: 25, UserAuthorized: true));
    True(iperf.Succeeded, "The iPerf3 fixture did not produce a successful result.");
    Equal<double?>(25_000_000d, iperf.SentBitsPerSecond);
    Equal<double?>(24_000_000d, iperf.ReceivedBitsPerSecond);
    True(iperfRunner.Arguments.Contains("--client") && iperfRunner.Arguments.Contains("iperf-fixture.local")
        && iperfRunner.Arguments.Contains("25M") && !iperfRunner.Arguments.Contains("--server"),
        "The iPerf3 client did not constrain itself to one capped client test.");
    await ThrowsAsync<InvalidOperationException>(() => new Iperf3Client(iperfRunner).RunAsync(
        new Iperf3Request("iperf-fixture.local", UserAuthorized: false)));
    Throws<ArgumentOutOfRangeException>(() => new Iperf3Request("iperf-fixture.local", DurationSeconds: 31,
        UserAuthorized: true).Validate());
    Throws<ArgumentOutOfRangeException>(() => new Iperf3Request("iperf-fixture.local", BitrateLimitMbps: 101,
        UserAuthorized: true).Validate());
    var absent = await new Iperf3Client(new FixtureExternalToolRunner(new ExternalToolExecution(false, null,
        string.Empty, string.Empty, "iperf3 is not installed"))).RunAsync(
            new Iperf3Request("iperf-fixture.local", UserAuthorized: true));
    True(!absent.Available && !absent.Succeeded && absent.Error!.Contains("not installed", StringComparison.Ordinal),
        "An unavailable iPerf3 executable should produce a clear graceful result.");

    var wifiSnapshot = WindowsNetshWifiSnapshotProvider.ParseOutput(
        "State : connected\r\nSSID : Fixture Wi-Fi\r\nBSSID : aa:bb:cc:dd:ee:ff\r\nSignal : 84%\r\nChannel : 149");
    var wifi = await new WifiConnectionAnalyzer(new FixtureWifiSnapshotProvider(wifiSnapshot)).AnalyzeAsync();
    True(wifi.Assessment.Contains("strong", StringComparison.Ordinal)
        && wifi.Assessment.Contains("does not", StringComparison.Ordinal), "Wi-Fi analysis must describe signal and its limits.");
    var unsupportedWifi = await new WifiConnectionAnalyzer(new UnsupportedWifiSnapshotProvider()).AnalyzeAsync();
    True(unsupportedWifi.Assessment.Contains("unavailable", StringComparison.OrdinalIgnoreCase),
        "Wi-Fi analysis must expose unsupported platforms clearly.");

    var captureDirectory = Path.Combine(Path.GetTempPath(), "nds-advanced-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(captureDirectory);
    var capturePath = Path.Combine(captureDirectory, "fixture.etl");
    try
    {
        var notElevatedRunner = new FixturePktmonRunner("Packet Monitor is stopped");
        var notElevated = new PktmonPacketCaptureService(notElevatedRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: false, toolPath: "pktmon.exe"));
        True(!notElevated.CheckReadiness().Available, "Packet capture should require an already elevated process.");
        await ThrowsAsync<InvalidOperationException>(() => notElevated.CaptureAsync(new PacketCaptureRequest(capturePath, 1, false)));
        Equal(0, notElevatedRunner.Calls.Count);
        var missingTool = new PktmonPacketCaptureService(notElevatedRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: true, toolPath: null));
        True(!missingTool.CheckReadiness().Available, "A missing pktmon tool should be reported as unavailable.");

        var activeRunner = new FixturePktmonRunner("Packet Monitor is running");
        var activeCapture = new PktmonPacketCaptureService(activeRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: true, toolPath: "pktmon.exe"));
        var active = await activeCapture.CaptureAsync(new PacketCaptureRequest(capturePath, 1, true));
        True(!active.Succeeded && activeRunner.Calls.Count == 1,
            "An existing packet capture must never be stopped or replaced by the app.");

        var unknownRunner = new FixturePktmonRunner("Packet Monitor status could not be read");
        var unknownCapture = new PktmonPacketCaptureService(unknownRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: true, toolPath: "pktmon.exe"));
        True(!(await unknownCapture.CaptureAsync(new PacketCaptureRequest(capturePath, 1, true))).Succeeded
            && unknownRunner.Calls.Count == 1, "Unrecognized pktmon state must fail closed.");

        var successRunner = new FixturePktmonRunner("Packet Monitor is not running", createOutputFile: true);
        var successCapture = new PktmonPacketCaptureService(successRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: true, toolPath: "pktmon.exe"));
        var successPath = Path.Combine(captureDirectory, "success.etl");
        var success = await successCapture.CaptureAsync(new PacketCaptureRequest(successPath, 1, true));
        True(success.Succeeded && success.Stopped && File.Exists(successPath),
            "A bounded packet capture should return its output path and stopped state.");

        using var captureCancellation = new CancellationTokenSource();
        var captureRunner = new FixturePktmonRunner("Packet Monitor is stopped", createOutputFile: true,
            onStart: captureCancellation.Cancel);
        var capture = new PktmonPacketCaptureService(captureRunner,
            new FixturePacketCaptureEnvironment(isWindows: true, isElevated: true, toolPath: "pktmon.exe"));
        var cancelledResult = await capture.CaptureAsync(new PacketCaptureRequest(capturePath, 1, true), captureCancellation.Token);
        True(cancelledResult.Cancelled && cancelledResult.Stopped && captureRunner.Calls.Any(call => call[0] == "stop"),
            "A cancelled capture must still issue a stop command.");
        var start = captureRunner.Calls.Single(call => call[0] == "start");
        True(start.Contains("--comp") && start.Contains("nics") && start.Contains("--pkt-size")
            && start.Contains("96") && start.Contains("--file-size") && start.Contains("64"),
            "Packet capture must remain limited to NICs, short packet snapshots and a bounded file.");
        Throws<ArgumentOutOfRangeException>(() => new PacketCaptureRequest(capturePath, 31, true).Validate());
    }
    finally
    {
        if (Directory.Exists(captureDirectory)) Directory.Delete(captureDirectory, recursive: true);
    }
}

static async Task DnsComparisonFixture()
{
    using var server = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
    var responseLoop = Task.Run(async () =>
    {
        for (var requestNumber = 0; requestNumber < 2; requestNumber++)
        {
            var request = await server.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await server.SendAsync(BuildDnsLoopbackAnswer(request.Buffer), request.RemoteEndPoint);
        }
    });
    var result = await new UdpDnsComparisonLookup(port).CompareAsync("localhost", IPAddress.Loopback,
        TimeSpan.FromSeconds(2));
    await responseLoop.WaitAsync(TimeSpan.FromSeconds(4));
    Equal<string?>(null, result.ResolverError);
    True(result.ResolverAddresses.Contains(IPAddress.Loopback.ToString())
        && result.ResolverAddresses.Contains(IPAddress.IPv6Loopback.ToString()), "Explicit A and AAAA DNS answers were not collected.");
    True(result.ResultsMatch == true, $"System and fixture DNS results should match: {result.SystemError} / {result.ResolverError}.");
}

static byte[] BuildDnsLoopbackAnswer(byte[] request)
{
    var offset = 12;
    while (offset < request.Length && request[offset] != 0) offset += request[offset] + 1;
    if (offset + 5 > request.Length) throw new InvalidDataException("DNS fixture query is truncated.");
    offset++;
    var type = BinaryPrimitives.ReadUInt16BigEndian(request.AsSpan(offset, 2));
    var questionEnd = offset + 4;
    var address = type switch
    {
        1 => IPAddress.Loopback.GetAddressBytes(),
        28 => IPAddress.IPv6Loopback.GetAddressBytes(),
        _ => throw new InvalidDataException($"Unexpected DNS question type {type}.")
    };
    var answer = new List<byte>(request.Length + 32);
    answer.AddRange(request.AsSpan(0, 2).ToArray());
    answer.AddRange([0x81, 0x80, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00]);
    answer.AddRange(request.AsSpan(12, questionEnd - 12).ToArray());
    answer.AddRange([0xC0, 0x0C, (byte)(type >> 8), (byte)type, 0x00, 0x01, 0x00, 0x00, 0x00, 0x3C,
        (byte)(address.Length >> 8), (byte)address.Length]);
    answer.AddRange(address);
    return answer.ToArray();
}

static async Task IncidentReportExports()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-report-tests", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var store = new SqliteEventStore(Path.Combine(folder, "report.db"));
    var incident = CreateFixtureIncident();
    await store.InitializeAsync();
    await store.SaveIncidentAsync(incident);
    await store.SaveDiagnosticAsync(new DiagnosticRecord(Guid.NewGuid(), incident.Id, "dns_comparison",
        DateTimeOffset.UtcNow, "loopback fixture", "{\"match\":true}"));
    await store.SaveDeviceAsync(new DeviceProfile("report-device", "<script>alert(1)</script>", "access-point",
        IsManuallyAdded: true, IpAddress: "192.168.1.2", MacAddress: "aa:bb:cc:dd:ee:ff"));
    await store.SaveDeviceAsync(new DeviceProfile("formula-device", " =1+1", "device", IsManuallyAdded: true));
    var document = await IncidentReportExporter.CreateAsync(incident, store);
    Equal(1, document.Diagnostics.Count);
    Equal(2, document.Devices.Count);
    True(document.SuggestedActions.Count >= 3, "Report is missing segment-specific investigation steps.");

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
