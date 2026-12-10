using System.Net;
using System.Net.Sockets;
using Nds.Core;
using Nds.Probes;

var checks = new (string Name, Func<Task> Run)[]
{
    ("DNS success and invalid name", DnsCheck),
    ("TCP loopback success", TcpSuccess),
    ("probe timeout", TimeoutCheck),
    ("HTTPS connection error", HttpsFailure),
    ("scheduler isolation and cancellation", SchedulerCheck),
    ("target and options validation", Validation)
};
var failures = 0;
foreach (var check in checks)
{
    try { await check.Run(); Console.WriteLine($"PASS {check.Name}"); }
    catch (Exception ex) { failures++; Console.Error.WriteLine($"FAIL {check.Name}: {ex.Message}"); }
}
Console.WriteLine($"{checks.Length - failures}/{checks.Length} probe checks passed.");
return failures == 0 ? 0 : 1;

static async Task DnsCheck()
{
    var probe = new DnsProbe();
    True((await probe.ExecuteAsync(new MonitorTarget("dns", "loopback", ProbeKind.Dns, "localhost"),
        TimeSpan.FromSeconds(3), CancellationToken.None)).Succeeded, "localhost did not resolve");
    var failed = await probe.ExecuteAsync(new MonitorTarget("dns-bad", "invalid name", ProbeKind.Dns, "invalid host name!"),
        TimeSpan.FromSeconds(3), CancellationToken.None);
    True(!failed.Succeeded, "Invalid name unexpectedly resolved");
}

static async Task TcpSuccess()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    var accept = listener.AcceptTcpClientAsync();
    var result = await new TcpProbe().ExecuteAsync(new MonitorTarget("tcp", "fixture", ProbeKind.Tcp,
        IPAddress.Loopback.ToString(), TargetRole.LocalDevice, port), TimeSpan.FromSeconds(2), CancellationToken.None);
    True(result.Succeeded, result.ErrorMessage ?? "Connect failed");
    using var client = await accept.WaitAsync(TimeSpan.FromSeconds(2));
}

static async Task TimeoutCheck()
{
    var result = await new SlowProbe().ExecuteAsync(new MonitorTarget("slow", "fixture", ProbeKind.Dns, "localhost"),
        TimeSpan.FromMilliseconds(30), CancellationToken.None);
    True(!result.Succeeded && result.ErrorCode == "timeout", $"Unexpected result: {result.ErrorCode}");
}

static async Task HttpsFailure()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    var result = await new HttpsProbe().ExecuteAsync(new MonitorTarget("https", "closed local port", ProbeKind.Https,
        "127.0.0.1", TargetRole.HttpsService, Uri: new Uri($"https://127.0.0.1:{port}/")),
        TimeSpan.FromSeconds(2), CancellationToken.None);
    True(!result.Succeeded, "HTTPS connection to a closed port succeeded");
}

static async Task SchedulerCheck()
{
    using var cts = new CancellationTokenSource();
    var scheduler = new ProbeScheduler([new ThrowingProbe()]);
    var target = new MonitorTarget("fault", "fault fixture", ProbeKind.Dns, "localhost");
    await using var sequence = scheduler.RunAsync([target], new ProbeOptions(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1)),
        "agent-test", cts.Token).GetAsyncEnumerator();
    True(await sequence.MoveNextAsync(), "No result was emitted");
    True(sequence.Current.ErrorCode == "probe_exception", "Worker exception did not become an isolated result");
    cts.Cancel();
    await ThrowsAsync<OperationCanceledException>(async () => await sequence.MoveNextAsync());
}

static Task Validation()
{
    Throws<ArgumentOutOfRangeException>(() => new MonitorTarget("x", "bad", ProbeKind.Tcp, "localhost").Validate());
    Throws<ArgumentOutOfRangeException>(() => new ProbeOptions(TimeSpan.Zero, TimeSpan.FromSeconds(1)).Validate());
    return Task.CompletedTask;
}

static void True(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}
static async Task ThrowsAsync<T>(Func<Task> action) where T : Exception
{
    try { await action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}");
}

sealed class SlowProbe : TimedProbe
{
    public override ProbeKind Kind => ProbeKind.Dns;
    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        return ProbeResult.Success(0);
    }
}

sealed class ThrowingProbe : IProbe
{
    public ProbeKind Kind => ProbeKind.Dns;
    public Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("fixture failure");
}
