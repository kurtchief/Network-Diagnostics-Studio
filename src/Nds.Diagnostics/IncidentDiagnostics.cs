using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading.Channels;
using Nds.Core;

namespace Nds.Diagnostics;

public sealed record IncidentDiagnosticRequest(IncidentRecord Incident, IReadOnlyList<MonitorTarget> Targets);

public interface IDiagnosticProvider
{
    string Kind { get; }
    Task<DiagnosticRecord> ExecuteAsync(IncidentDiagnosticRequest request, CancellationToken cancellationToken);
}

/// <summary>In-process queue for incident diagnostics; pressure is reported instead of silently growing memory use.</summary>
public sealed class IncidentDiagnosticQueue
{
    private readonly Channel<IncidentDiagnosticRequest> _channel;

    public IncidentDiagnosticQueue(int capacity = 16)
    {
        if (capacity is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(capacity));
        _channel = Channel.CreateBounded<IncidentDiagnosticRequest>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    public bool TryEnqueue(IncidentDiagnosticRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Targets.Count > 128) throw new ArgumentOutOfRangeException(nameof(request), "A diagnostic request may include at most 128 configured targets.");
        return _channel.Writer.TryWrite(request);
    }

    public IAsyncEnumerable<IncidentDiagnosticRequest> ReadAllAsync(CancellationToken cancellationToken = default) =>
        _channel.Reader.ReadAllAsync(cancellationToken);

    public void Complete(Exception? error = null) => _channel.Writer.TryComplete(error);
}

public sealed record WifiInterfaceSnapshot(bool Supported, string? Ssid, string? Bssid,
    int? SignalPercent, int? Channel, string? State, string? Warning);

public interface IWifiSnapshotProvider
{
    Task<WifiInterfaceSnapshot> CaptureAsync(CancellationToken cancellationToken = default);
}

public sealed class UnsupportedWifiSnapshotProvider : IWifiSnapshotProvider
{
    public Task<WifiInterfaceSnapshot> CaptureAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new WifiInterfaceSnapshot(false, null, null, null, null, null,
            "Wi-Fi details are unavailable on this platform or adapter."));
}

public sealed class WindowsNetshWifiSnapshotProvider(IInventoryCommandRunner runner) : IWifiSnapshotProvider
{
    public async Task<WifiInterfaceSnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            return new WifiInterfaceSnapshot(false, null, null, null, null, null, "Wi-Fi interface details are only supported on Windows.");
        var command = await runner.RunAsync(Path.Combine(Environment.SystemDirectory, "netsh.exe"),
            ["wlan", "show", "interfaces"], cancellationToken).ConfigureAwait(false);
        if (!command.Succeeded)
            return new WifiInterfaceSnapshot(false, null, null, null, null, null, command.Error ?? "Windows did not provide Wi-Fi interface details.");
        return ParseOutput(command.Output);
    }

    public static WifiInterfaceSnapshot ParseOutput(string output)
    {
        string? ssid = null;
        string? bssid = null;
        string? state = null;
        int? signal = null;
        int? channel = null;
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf(':');
            if (separator < 0) continue;
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase)) ssid = value;
            else if (key.Equals("BSSID", StringComparison.OrdinalIgnoreCase)) bssid = value;
            else if (key.Equals("State", StringComparison.OrdinalIgnoreCase)) state = value;
            else if (key.Equals("Signal", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value.TrimEnd('%'), out var parsedSignal)) signal = Math.Clamp(parsedSignal, 0, 100);
            else if (key.Equals("Channel", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(value, out var parsedChannel)) channel = parsedChannel;
        }
        var supported = ssid is not null || bssid is not null || state is not null;
        return new WifiInterfaceSnapshot(supported, ssid, bssid, signal, channel, state,
            supported ? null : "The Windows Wi-Fi command returned no supported interface fields; localized output may be unsupported.");
    }
}

public sealed class NetworkSnapshotDiagnosticProvider(NetworkInventoryService inventory, IWifiSnapshotProvider wifi) : IDiagnosticProvider
{
    public string Kind => "network_snapshot";

    public async Task<DiagnosticRecord> ExecuteAsync(IncidentDiagnosticRequest request, CancellationToken cancellationToken)
    {
        var snapshot = await inventory.CaptureAsync(cancellationToken).ConfigureAwait(false);
        var wifiSnapshot = await wifi.CaptureAsync(cancellationToken).ConfigureAwait(false);
        var payload = JsonSerializer.Serialize(new { snapshot, wifi = wifiSnapshot }, JsonOptions);
        return new DiagnosticRecord(Guid.NewGuid(), request.Incident.Id, Kind, DateTimeOffset.UtcNow,
            "local interface, route, neighbor and Wi-Fi providers", payload);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

public sealed record TraceRouteHop(int Ttl, string? Address, string Status, double? LatencyMs);
public sealed record TraceRouteResult(string Destination, IReadOnlyList<TraceRouteHop> Hops, string? Error = null);

public interface ITraceRouteExecutor
{
    Task<TraceRouteResult> TraceAsync(string destination, int maximumHops, TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class PingTtlTraceRouteExecutor : ITraceRouteExecutor
{
    private static readonly byte[] Payload = Encoding.ASCII.GetBytes("Network Diagnostics Studio");

    public async Task<TraceRouteResult> TraceAsync(string destination, int maximumHops, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destination)) throw new ArgumentException("A trace destination is required.", nameof(destination));
        if (maximumHops is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(maximumHops));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        IPAddress address;
        try
        {
            address = IPAddress.TryParse(destination, out var literal) ? literal
                : (await Dns.GetHostAddressesAsync(destination, cancellationToken).WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false))
                    .FirstOrDefault() ?? throw new SocketException((int)SocketError.HostNotFound);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new TraceRouteResult(destination, [], $"Destination resolution timed out: {ex.Message}");
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            return new TraceRouteResult(destination, [], $"Destination resolution failed: {ex.Message}");
        }

        var hops = new List<TraceRouteHop>();
        using var ping = new Ping();
        for (var ttl = 1; ttl <= maximumHops; ttl++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var reply = await ping.SendPingAsync(address, (int)timeout.TotalMilliseconds, Payload,
                    new PingOptions(ttl, dontFragment: true)).WaitAsync(cancellationToken).ConfigureAwait(false);
                timer.Stop();
                var reached = reply.Status == IPStatus.Success;
                hops.Add(new TraceRouteHop(ttl, reply.Address?.ToString(), reply.Status.ToString(),
                    reply.Status is IPStatus.Success or IPStatus.TtlExpired ? timer.Elapsed.TotalMilliseconds : null));
                if (reached) break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is PingException or SocketException or TimeoutException)
            {
                timer.Stop();
                hops.Add(new TraceRouteHop(ttl, null, ex is TimeoutException ? "TimedOut" : ex.GetType().Name, null));
            }
        }
        return new TraceRouteResult(address.ToString(), hops,
            hops.Count == maximumHops && hops.LastOrDefault()?.Status != IPStatus.Success.ToString()
                ? "The destination was not reached within the hop limit." : null);
    }
}

public sealed class TraceRouteDiagnosticProvider(ITraceRouteExecutor tracer) : IDiagnosticProvider
{
    public string Kind => "traceroute";

    public async Task<DiagnosticRecord> ExecuteAsync(IncidentDiagnosticRequest request, CancellationToken cancellationToken)
    {
        var impacted = request.Incident.Analysis.ImpactedTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targets = request.Targets.Where(target => target.Kind == ProbeKind.Icmp && IPAddress.TryParse(target.Host, out _)
                && (impacted.Count == 0 || impacted.Contains(target.Id) || impacted.Contains(target.Name)))
            .Take(2).ToArray();
        var results = new List<TraceRouteResult>();
        foreach (var target in targets)
            results.Add(await tracer.TraceAsync(target.Host, 20, TimeSpan.FromMilliseconds(700), cancellationToken).ConfigureAwait(false));
        return new DiagnosticRecord(Guid.NewGuid(), request.Incident.Id, Kind, DateTimeOffset.UtcNow,
            "bounded ICMP TTL probes; maximum 2 destinations and 20 hops", JsonSerializer.Serialize(results, JsonOptions));
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}

public sealed record DnsComparisonResult(string HostName, string Resolver, IReadOnlyList<string> SystemAddresses,
    IReadOnlyList<string> ResolverAddresses, string? SystemError, string? ResolverError, bool? ResultsMatch);

public interface IDnsComparisonLookup
{
    Task<DnsComparisonResult> CompareAsync(string hostName, IPAddress resolver, TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed class UdpDnsComparisonLookup : IDnsComparisonLookup
{
    private static readonly RandomNumberGenerator Random = RandomNumberGenerator.Create();
    private readonly int _port;

    public UdpDnsComparisonLookup(int port = 53)
    {
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        _port = port;
    }

    public async Task<DnsComparisonResult> CompareAsync(string hostName, IPAddress resolver, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(hostName) || hostName.Length > 253) throw new ArgumentException("A valid DNS host name is required.", nameof(hostName));
        if (resolver.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)) throw new ArgumentException("A literal DNS resolver address is required.", nameof(resolver));
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(3)) throw new ArgumentOutOfRangeException(nameof(timeout));
        var systemAddresses = new List<string>();
        string? systemError = null;
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            var resolved = await Dns.GetHostAddressesAsync(hostName, timeoutSource.Token).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            systemAddresses.AddRange(resolved.Select(address => address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { systemError = "System resolver timed out."; }
        catch (Exception ex) when (ex is SocketException or TimeoutException) { systemError = ex.Message; }

        var explicitAddresses = new List<string>();
        string? resolverError = null;
        try
        {
            using var resolverTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            resolverTimeout.CancelAfter(timeout);
            foreach (var type in new ushort[] { 1, 28 })
            {
                var query = BuildQuery(hostName, type);
                var response = await QueryAsync(resolver, _port, query, resolverTimeout.Token).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                explicitAddresses.AddRange(ParseAnswers(response, BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(0, 2)))
                    .Select(address => address.ToString()));
            }
            explicitAddresses = explicitAddresses.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { resolverError = "Configured resolver timed out."; }
        catch (Exception ex) when (ex is SocketException or InvalidDataException or TimeoutException or ArgumentException)
        { resolverError = ex.Message; }

        bool? match = systemError is null && resolverError is null
            ? systemAddresses.Order(StringComparer.OrdinalIgnoreCase).SequenceEqual(explicitAddresses.Order(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
            : null;
        return new DnsComparisonResult(hostName, resolver.ToString(), systemAddresses, explicitAddresses,
            systemError, resolverError, match);
    }

    private static byte[] BuildQuery(string hostName, ushort type)
    {
        var asciiName = new IdnMapping().GetAscii(hostName.TrimEnd('.'));
        var query = new List<byte>(512);
        Span<byte> idBytes = stackalloc byte[2];
        Random.GetBytes(idBytes);
        query.AddRange(idBytes.ToArray());
        query.AddRange([0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        foreach (var label in asciiName.Split('.'))
        {
            var bytes = Encoding.ASCII.GetBytes(label);
            if (bytes.Length is < 1 or > 63) throw new ArgumentException("DNS labels must contain 1 to 63 ASCII characters.", nameof(hostName));
            query.Add((byte)bytes.Length);
            query.AddRange(bytes);
        }
        query.Add(0);
        query.Add((byte)(type >> 8)); query.Add((byte)type);
        query.Add(0); query.Add(1);
        return query.ToArray();
    }

    private static async Task<byte[]> QueryAsync(IPAddress resolver, int port, byte[] query, CancellationToken cancellationToken)
    {
        using var client = new UdpClient(resolver.AddressFamily);
        client.Connect(resolver, port);
        await client.SendAsync(query, cancellationToken).ConfigureAwait(false);
        var response = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
        return response.Buffer;
    }

    private static IReadOnlyList<IPAddress> ParseAnswers(byte[] response, ushort expectedId)
    {
        if (response.Length < 12 || BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(0, 2)) != expectedId)
            throw new InvalidDataException("DNS response header or query ID is invalid.");
        if ((response[2] & 0x80) == 0) throw new InvalidDataException("Configured resolver returned a non-response packet.");
        var code = response[3] & 0x0f;
        if (code != 0) throw new InvalidDataException($"Configured resolver returned DNS response code {code}.");
        var questionCount = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(4, 2));
        var answerCount = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(6, 2));
        var offset = 12;
        for (var index = 0; index < questionCount; index++)
        {
            SkipName(response, ref offset);
            offset = checked(offset + 4);
        }
        var addresses = new List<IPAddress>();
        for (var index = 0; index < answerCount; index++)
        {
            SkipName(response, ref offset);
            if (offset + 10 > response.Length) throw new InvalidDataException("DNS response record is truncated.");
            var type = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset, 2));
            var @class = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset + 2, 2));
            var dataLength = BinaryPrimitives.ReadUInt16BigEndian(response.AsSpan(offset + 8, 2));
            offset += 10;
            if (offset + dataLength > response.Length) throw new InvalidDataException("DNS response payload is truncated.");
            if (@class == 1 && type == 1 && dataLength == 4) addresses.Add(new IPAddress(response.AsSpan(offset, 4)));
            else if (@class == 1 && type == 28 && dataLength == 16) addresses.Add(new IPAddress(response.AsSpan(offset, 16)));
            offset += dataLength;
        }
        return addresses;
    }

    private static void SkipName(byte[] packet, ref int offset)
    {
        var jumped = false;
        var originalEnd = offset;
        var hops = 0;
        while (true)
        {
            if (offset >= packet.Length || ++hops > 128) throw new InvalidDataException("DNS name is malformed.");
            var length = packet[offset++];
            if (length == 0) break;
            if ((length & 0xc0) == 0xc0)
            {
                if (offset >= packet.Length) throw new InvalidDataException("DNS compression pointer is truncated.");
                var pointer = ((length & 0x3f) << 8) | packet[offset++];
                if (pointer >= packet.Length) throw new InvalidDataException("DNS compression pointer is invalid.");
                if (!jumped) originalEnd = offset;
                offset = pointer;
                jumped = true;
            }
            else
            {
                if (length > 63 || offset + length > packet.Length) throw new InvalidDataException("DNS label is malformed.");
                offset += length;
            }
        }
        if (jumped) offset = originalEnd;
    }
}

public sealed class DnsComparisonDiagnosticProvider(IDnsComparisonLookup lookup, NetworkInventoryService inventory) : IDiagnosticProvider
{
    public string Kind => "dns_comparison";

    public async Task<DiagnosticRecord> ExecuteAsync(IncidentDiagnosticRequest request, CancellationToken cancellationToken)
    {
        var snapshot = await inventory.CaptureAsync(cancellationToken).ConfigureAwait(false);
        var resolvers = snapshot.Adapters.SelectMany(adapter => adapter.DnsServers)
            .Select(value => IPAddress.TryParse(value, out var address) ? address : null)
            .Where(address => address is not null).Cast<IPAddress>()
            .Distinct().Take(2).ToArray();
        var impacted = request.Incident.Analysis.ImpactedTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hosts = request.Targets.Where(target => target.Kind == ProbeKind.Dns && !IPAddress.TryParse(target.Host, out _)
                && (impacted.Count == 0 || impacted.Contains(target.Id) || impacted.Contains(target.Name)))
            .Select(target => target.Host.TrimEnd('.')).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        var results = new List<DnsComparisonResult>();
        foreach (var host in hosts)
            foreach (var resolver in resolvers)
                results.Add(await lookup.CompareAsync(host, resolver, TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false));
        var payload = JsonSerializer.Serialize(new
        {
            resolvers,
            hosts,
            results,
            warning = resolvers.Length == 0 ? "No configured local DNS resolver addresses were available." : null
        }, JsonOptions);
        return new DiagnosticRecord(Guid.NewGuid(), request.Incident.Id, Kind, DateTimeOffset.UtcNow,
            "system resolver compared with up to two local configured DNS servers", payload);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
