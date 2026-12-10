using System.Net;
using System.Net.Sockets;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Probes;
using Nds.Storage;

var tests = new (string Name, Func<Task> Run)[]
{
    ("target validation", TargetValidation),
    ("DNS success and name error", DnsResults),
    ("TCP loopback success", TcpLoopbackSuccess),
    ("probe timeout", ProbeTimeout),
    ("HTTPS connection error", HttpsConnectionError),
    ("scheduler cancellation and fault isolation", SchedulerCancellation),
    ("SQLite persistence, migration, restart, retention, and backup", StorageRoundTrip),
    ("legacy device schema migration and topology storage", DeviceSchemaMigration),
    ("SQLite lock timeout is bounded", StorageLockBehavior),
    ("network inventory parsers and graceful warnings", NetworkInventoryFixtures),
    ("authorized subnet discovery bounds and local scope", BoundedSubnetDiscovery),
    ("vendor dataset and topology validation", VendorAndTopologyValidation),
    ("bounded incident diagnostics queue", DiagnosticQueueBounds),
    ("traceroute and Wi-Fi diagnostic fixtures", DiagnosticProviderFixtures),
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

static async Task DeviceSchemaMigration()
{
    var folder = Path.Combine(Path.GetTempPath(), "nds-device-migration", Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    var database = Path.Combine(folder, "legacy.db");
    await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
    {
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE devices (id TEXT PRIMARY KEY, name TEXT NOT NULL, kind TEXT NOT NULL, parent_id TEXT NULL, topology_segment TEXT NULL, is_manual INTEGER NOT NULL, updated_utc TEXT NOT NULL); INSERT INTO devices VALUES ('legacy-device','Legacy AP','access-point',NULL,'MoCA',0,'2026-01-01T00:00:00Z'); PRAGMA user_version=1;";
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
    var gateway = analyzer.Analyze([S("a", "gw", TargetRole.Gateway, false), S("b", "gw", TargetRole.Gateway, false)]);
    Equal(IncidentSegment.GatewayOrLan, gateway?.Segment);
    True(gateway!.ContraryEvidence.Count > 0, "Gateway result lacks uncertainty evidence.");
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
