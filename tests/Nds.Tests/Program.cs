using System.Net;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using Nds.Core;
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
    ("SQLite lock timeout is bounded", StorageLockBehavior),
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
    await store.SaveDeviceAsync(new DeviceProfile("device-a", "Manual AP", "access-point", TopologySegment: "MoCA", IsManuallyAdded: true));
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
    await restarted.PruneSamplesAsync(timestamp.AddSeconds(1));
    Equal(0, (await restarted.GetSamplesAsync(timestamp.AddMinutes(-1), timestamp.AddMinutes(1))).Count);
    SqliteConnection.ClearAllPools();
    Directory.Delete(folder, recursive: true);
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
