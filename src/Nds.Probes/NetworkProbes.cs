using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Nds.Core;

namespace Nds.Probes;

public abstract class TimedProbe : IProbe
{
    public abstract ProbeKind Kind { get; }

    public async Task<ProbeResult> ExecuteAsync(MonitorTarget target, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        target.Validate();
        if (target.Kind != Kind) return ProbeResult.Failure("wrong_probe", $"Target requires {target.Kind}.");
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var timer = Stopwatch.StartNew();
        try
        {
            var result = await ExecuteCoreAsync(target, timeoutCts.Token).ConfigureAwait(false);
            timer.Stop();
            return result with { LatencyMs = result.LatencyMs ?? timer.Elapsed.TotalMilliseconds };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return ProbeResult.Failure("timeout", $"Probe exceeded {timeout.TotalMilliseconds:0} ms.", timer.Elapsed.TotalMilliseconds);
        }
        catch (SocketException ex)
        {
            return ProbeResult.Failure($"socket_{ex.SocketErrorCode.ToString().ToLowerInvariant()}", ex.Message,
                timer.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or PingException or IOException or ArgumentException)
        {
            return ProbeResult.Failure(ex.GetType().Name, ex.Message, timer.Elapsed.TotalMilliseconds);
        }
    }

    protected abstract Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken);
}

public sealed class IcmpProbe : TimedProbe
{
    public override ProbeKind Kind => ProbeKind.Icmp;

    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken)
    {
        using var ping = new Ping();
        var reply = await ping.SendPingAsync(target.Host, TimeSpan.FromSeconds(30), new byte[32],
            new PingOptions(64, true), cancellationToken).ConfigureAwait(false);
        return reply.Status == IPStatus.Success
            ? ProbeResult.Success(reply.RoundtripTime)
            : ProbeResult.Failure($"icmp_{reply.Status.ToString().ToLowerInvariant()}", reply.Status.ToString(), reply.RoundtripTime);
    }
}

public sealed class DnsProbe : TimedProbe
{
    public override ProbeKind Kind => ProbeKind.Dns;

    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken)
    {
        var addresses = await Dns.GetHostAddressesAsync(target.Host, cancellationToken).ConfigureAwait(false);
        return addresses.Length > 0 ? ProbeResult.Success(0) : ProbeResult.Failure("dns_no_records", "No address records were returned.");
    }
}

public sealed class TcpProbe : TimedProbe
{
    public override ProbeKind Kind => ProbeKind.Tcp;

    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(target.Host, target.Port!.Value, cancellationToken).ConfigureAwait(false);
        return ProbeResult.Success(0);
    }
}

public sealed class HttpsProbe : TimedProbe
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(30),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public override ProbeKind Kind => ProbeKind.Https;

    protected override async Task<ProbeResult> ExecuteCoreAsync(MonitorTarget target, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, target.Uri);
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        return (int)response.StatusCode < 500
            ? ProbeResult.Success(0)
            : ProbeResult.Failure($"http_{(int)response.StatusCode}", $"Service returned HTTP {(int)response.StatusCode}.");
    }
}
