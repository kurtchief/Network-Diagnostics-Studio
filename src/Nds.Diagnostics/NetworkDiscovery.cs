using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Text;
using Nds.Core;
using Nds.Probes;

namespace Nds.Diagnostics;

public sealed record InventoryReadResult<T>(IReadOnlyList<T> Items, string? Warning = null);

public sealed record InventoryCommandResult(bool Succeeded, string Output, string? Error = null);

public interface IInventoryCommandRunner
{
    Task<InventoryCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

public interface INetworkInventorySource
{
    IReadOnlyList<NetworkAdapterSnapshot> GetAdapters();
    Task<InventoryReadResult<RouteSnapshot>> GetRoutesAsync(CancellationToken cancellationToken = default);
    Task<InventoryReadResult<NeighborSnapshot>> GetNeighborsAsync(CancellationToken cancellationToken = default);
}

public sealed class BoundedInventoryCommandRunner : IInventoryCommandRunner
{
    private static readonly TimeSpan MaxRuntime = TimeSpan.FromSeconds(3);
    private const int MaxOutputCharacters = 1_000_000;

    public async Task<InventoryCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        try
        {
            if (!process.Start()) return new InventoryCommandResult(false, string.Empty, "The inventory command did not start.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return new InventoryCommandResult(false, string.Empty, $"The optional inventory command is unavailable: {ex.Message}");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MaxRuntime);
        try
        {
            var stdout = ReadLimitedAsync(process.StandardOutput, MaxOutputCharacters, timeout.Token);
            var stderr = ReadLimitedAsync(process.StandardError, MaxOutputCharacters, timeout.Token);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var output = await stdout.ConfigureAwait(false);
            var error = await stderr.ConfigureAwait(false);
            return process.ExitCode == 0
                ? new InventoryCommandResult(true, output)
                : new InventoryCommandResult(false, output, string.IsNullOrWhiteSpace(error)
                    ? $"The inventory command exited with code {process.ExitCode}." : error.Trim());
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            cancellationToken.ThrowIfCancellationRequested();
            return new InventoryCommandResult(false, string.Empty, "The inventory command exceeded its three-second limit.");
        }
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, int limit, CancellationToken cancellationToken)
    {
        var output = new StringBuilder(Math.Min(limit, 16_384));
        var buffer = new char[8192];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) return output.ToString();
            var remaining = limit - output.Length;
            if (remaining > 0) output.Append(buffer, 0, Math.Min(remaining, read));
        }
    }
}

public sealed class SystemNetworkInventorySource(IInventoryCommandRunner? commandRunner = null) : INetworkInventorySource
{
    private readonly IInventoryCommandRunner _commandRunner = commandRunner ?? new BoundedInventoryCommandRunner();

    public IReadOnlyList<NetworkAdapterSnapshot> GetAdapters()
    {
        var result = new List<NetworkAdapterSnapshot>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var properties = adapter.GetIPProperties();
                var addresses = properties.UnicastAddresses
                    .Where(unicast => unicast.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
                    .Select(unicast => new InterfaceAddress(unicast.Address.ToString(), Math.Clamp(unicast.PrefixLength, 0, 128)))
                    .ToArray();
                var gateways = properties.GatewayAddresses.Select(gateway => gateway.Address)
                    .Where(address => !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any))
                    .Select(address => address.ToString()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var dnsServers = properties.DnsAddresses.Select(address => address.ToString())
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var mac = adapter.GetPhysicalAddress().GetAddressBytes();
                result.Add(new NetworkAdapterSnapshot(adapter.Id, adapter.Name, adapter.Description, adapter.NetworkInterfaceType.ToString(),
                    adapter.OperationalStatus.ToString(), mac.Length is 6 or 8 ? string.Join(':', mac.Select(value => value.ToString("X2", CultureInfo.InvariantCulture))) : null,
                    addresses, gateways, dnsServers));
            }
            catch (NetworkInformationException) { }
        }
        return result;
    }

    public async Task<InventoryReadResult<RouteSnapshot>> GetRoutesAsync(CancellationToken cancellationToken = default)
    {
        InventoryCommandResult command;
        if (OperatingSystem.IsWindows())
            command = await _commandRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "route.exe"), ["print", "-4"], cancellationToken).ConfigureAwait(false);
        else if (OperatingSystem.IsLinux())
            command = await _commandRunner.RunAsync(FindLinuxIpCommand(), ["-4", "route", "show"], cancellationToken).ConfigureAwait(false);
        else
            return new InventoryReadResult<RouteSnapshot>([], "Route-table inventory is not available on this operating system.");

        if (!command.Succeeded) return new InventoryReadResult<RouteSnapshot>([], command.Error ?? "Route-table inventory is unavailable.");
        var routes = OperatingSystem.IsWindows() ? ParseWindowsRoutes(command.Output) : ParseIpRoutes(command.Output);
        return new InventoryReadResult<RouteSnapshot>(routes,
            routes.Count == 0 ? "The operating system returned no parseable IPv4 routes." : null);
    }

    public async Task<InventoryReadResult<NeighborSnapshot>> GetNeighborsAsync(CancellationToken cancellationToken = default)
    {
        InventoryCommandResult command;
        if (OperatingSystem.IsWindows())
            command = await _commandRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "arp.exe"), ["-a"], cancellationToken).ConfigureAwait(false);
        else if (OperatingSystem.IsLinux())
            command = await _commandRunner.RunAsync(FindLinuxIpCommand(), ["neigh", "show"], cancellationToken).ConfigureAwait(false);
        else
            return new InventoryReadResult<NeighborSnapshot>([], "Neighbor-table inventory is not available on this operating system.");

        if (!command.Succeeded) return new InventoryReadResult<NeighborSnapshot>([], command.Error ?? "Neighbor-table inventory is unavailable.");
        var neighbors = OperatingSystem.IsWindows() ? ParseWindowsNeighbors(command.Output) : ParseIpNeighbors(command.Output);
        return new InventoryReadResult<NeighborSnapshot>(neighbors,
            neighbors.Count == 0 ? "The operating system returned no parseable neighbor entries; elevation may be required on some hosts." : null);
    }

    public static IReadOnlyList<RouteSnapshot> ParseWindowsRoutes(string output)
    {
        var result = new List<RouteSnapshot>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var columns = Regex.Split(line.Trim(), @"\s+");
            if (columns.Length < 5 || !IPAddress.TryParse(columns[0], out var destination)
                || destination.AddressFamily != AddressFamily.InterNetwork || !IPAddress.TryParse(columns[1], out var mask)
                || mask.AddressFamily != AddressFamily.InterNetwork
                || !IPAddress.TryParse(columns[3], out var adapterAddress)
                || !int.TryParse(columns[4], NumberStyles.None, CultureInfo.InvariantCulture, out var metric)) continue;
            try
            {
                var prefix = CidrRange.PrefixFromMask(mask);
                var range = CidrRange.TryParse($"{destination}/{prefix}", out var parsed) ? parsed : default;
                var nextHop = IPAddress.TryParse(columns[2], out var parsedNextHop) ? parsedNextHop.ToString() : "0.0.0.0";
                result.Add(new RouteSnapshot(range.Cidr, nextHop, adapterAddress.ToString(), metric,
                    $"Windows IPv4 route table ({columns[2]})"));
            }
            catch (FormatException) { }
        }
        return result;
    }

    public static IReadOnlyList<RouteSnapshot> ParseIpRoutes(string output)
    {
        var result = new List<RouteSnapshot>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = Regex.Split(line.Trim(), @"\s+");
            if (tokens.Length == 0) continue;
            var index = 0;
            var destination = tokens[index++] == "default" ? "0.0.0.0/0" : tokens[0].Contains('/') ? tokens[0] : $"{tokens[0]}/32";
            string? nextHop = null;
            string? interfaceId = null;
            var metric = 0;
            for (; index < tokens.Length; index++)
            {
                if (tokens[index] == "via" && index + 1 < tokens.Length) nextHop = tokens[++index];
                else if (tokens[index] == "dev" && index + 1 < tokens.Length) interfaceId = tokens[++index];
                else if (tokens[index] == "metric" && index + 1 < tokens.Length)
                    int.TryParse(tokens[++index], NumberStyles.None, CultureInfo.InvariantCulture, out metric);
            }
            if (interfaceId is null || !CidrRange.TryParse(destination, out var range)) continue;
            result.Add(new RouteSnapshot(range.Cidr, nextHop ?? "0.0.0.0", interfaceId, metric, "Linux IPv4 route table"));
        }
        return result;
    }

    public static IReadOnlyList<NeighborSnapshot> ParseWindowsNeighbors(string output)
    {
        var result = new List<NeighborSnapshot>();
        string interfaceId = "unknown";
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var header = Regex.Match(line, @"^\s*Interface:\s*(?<address>(?:\d{1,3}\.){3}\d{1,3})", RegexOptions.IgnoreCase);
            if (header.Success) { interfaceId = header.Groups["address"].Value; continue; }
            var match = Regex.Match(line,
                @"^\s*(?<ip>(?:\d{1,3}\.){3}\d{1,3})\s+(?<mac>(?:[0-9a-f]{2}[-:]){5}[0-9a-f]{2})\s+(?<state>\w+)", RegexOptions.IgnoreCase);
            if (!match.Success || !IPAddress.TryParse(match.Groups["ip"].Value, out var ip)
                || !MacAddress.TryNormalize(match.Groups["mac"].Value, out var mac)) continue;
            result.Add(new NeighborSnapshot(ip.ToString(), mac, match.Groups["state"].Value, interfaceId));
        }
        return result;
    }

    public static IReadOnlyList<NeighborSnapshot> ParseIpNeighbors(string output)
    {
        var result = new List<NeighborSnapshot>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var tokens = Regex.Split(line.Trim(), @"\s+");
            if (tokens.Length < 3 || !IPAddress.TryParse(tokens[0], out var ip)) continue;
            var interfaceIndex = Array.IndexOf(tokens, "dev");
            var macIndex = Array.IndexOf(tokens, "lladdr");
            var mac = macIndex >= 0 && macIndex + 1 < tokens.Length && MacAddress.TryNormalize(tokens[macIndex + 1], out var normalized)
                ? normalized : null;
            var interfaceId = interfaceIndex >= 0 && interfaceIndex + 1 < tokens.Length ? tokens[interfaceIndex + 1] : "unknown";
            result.Add(new NeighborSnapshot(ip.ToString(), mac, tokens[^1], interfaceId));
        }
        return result;
    }

    private static string FindLinuxIpCommand() => new[] { "/usr/sbin/ip", "/usr/bin/ip", "/sbin/ip", "/bin/ip" }
        .FirstOrDefault(File.Exists) ?? "/usr/sbin/ip";
}

public sealed class NetworkInventoryService(INetworkInventorySource source)
{
    public async Task<NetworkInventorySnapshot> CaptureAsync(CancellationToken cancellationToken = default)
    {
        var warnings = new List<string>();
        var routes = await source.GetRoutesAsync(cancellationToken).ConfigureAwait(false);
        var neighbors = await source.GetNeighborsAsync(cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(routes.Warning)) warnings.Add(routes.Warning);
        if (!string.IsNullOrWhiteSpace(neighbors.Warning)) warnings.Add(neighbors.Warning);
        return new NetworkInventorySnapshot(DateTimeOffset.UtcNow, source.GetAdapters(), routes.Items,
            neighbors.Items, warnings);
    }
}

public interface IReverseDnsResolver
{
    Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellationToken);
}

public sealed class SystemReverseDnsResolver : IReverseDnsResolver
{
    public async Task<string?> ResolveAsync(IPAddress address, CancellationToken cancellationToken)
    {
        try
        {
            var result = await Dns.GetHostEntryAsync(address.ToString(), cancellationToken).ConfigureAwait(false);
            return string.Equals(result.HostName, address.ToString(), StringComparison.OrdinalIgnoreCase) ? null : result.HostName;
        }
        catch (SocketException) { return null; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }
}

public sealed class SubnetDiscoveryService(INetworkInventorySource inventory, IProbe icmpProbe,
    IReverseDnsResolver? reverseDnsResolver = null)
{
    private readonly IReverseDnsResolver _reverseDns = reverseDnsResolver ?? new SystemReverseDnsResolver();

    public async Task<IReadOnlyList<DiscoveredHost>> ScanAsync(SubnetScanRequest request,
        CancellationToken cancellationToken = default)
    {
        request.Validate();
        if (!CidrRange.TryParse(request.Cidr, out var requestedRange)) throw new FormatException("The IPv4 scan range is invalid.");
        if (requestedRange.HostCount > request.MaximumHosts)
            throw new ArgumentOutOfRangeException(nameof(request), $"The selected range contains {requestedRange.HostCount} usable host addresses, exceeding the {request.MaximumHosts}-host scan limit.");

        var adapter = inventory.GetAdapters().SingleOrDefault(candidate => candidate.Id.Equals(request.InterfaceId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The selected network interface is no longer available.");
        var localRanges = adapter.Addresses.Where(address => IPAddress.TryParse(address.Address, out var parsed)
                && parsed.AddressFamily == AddressFamily.InterNetwork && address.PrefixLength is >= 0 and <= 32)
            .Select(address => CidrRange.TryParse($"{address.Address}/{address.PrefixLength}", out var range) ? range : (CidrRange?)null)
            .Where(range => range is not null).Select(range => range!.Value).ToArray();
        if (!localRanges.Any(range => range.Contains(requestedRange)))
            throw new InvalidOperationException("Discovery scope must be within an IPv4 subnet assigned to the selected local adapter.");

        var neighbors = await inventory.GetNeighborsAsync(cancellationToken).ConfigureAwait(false);
        var byIp = neighbors.Items.GroupBy(item => item.IpAddress, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var addresses = requestedRange.GetHostAddresses().ToArray();
        using var concurrency = new SemaphoreSlim(request.MaximumConcurrency, request.MaximumConcurrency);
        var timeout = request.Timeout ?? TimeSpan.FromMilliseconds(800);
        var tasks = addresses.Select(ProbeHostAsync).ToArray();
        return await Task.WhenAll(tasks).ConfigureAwait(false);

        async Task<DiscoveredHost> ProbeHostAsync(IPAddress address)
        {
            await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var target = new MonitorTarget($"discovery-{address}", address.ToString(), ProbeKind.Icmp, address.ToString(), TargetRole.LocalDevice);
                ProbeResult probe;
                try { probe = await icmpProbe.ExecuteAsync(target, timeout, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { probe = ProbeResult.Failure("probe_exception", ex.Message); }
                string? hostName = null;
                if (probe.Succeeded)
                {
                    using var dnsTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    dnsTimeout.CancelAfter(TimeSpan.FromSeconds(2));
                    hostName = await _reverseDns.ResolveAsync(address, dnsTimeout.Token).ConfigureAwait(false);
                }
                byIp.TryGetValue(address.ToString(), out var neighbor);
                return new DiscoveredHost(address.ToString(), hostName, probe.Succeeded, probe.LatencyMs,
                    probe.ErrorCode, neighbor?.MacAddress);
            }
            finally { concurrency.Release(); }
        }
    }
}

public sealed class OuiVendorDatabase
{
    private readonly IReadOnlyDictionary<string, string> _vendors;

    private OuiVendorDatabase(IReadOnlyDictionary<string, string> vendors) => _vendors = vendors;

    public int Count => _vendors.Count;

    public static async Task<OuiVendorDatabase> LoadCsvAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The selected vendor dataset was not found.", path);
        if (file.Length > 10_000_000) throw new InvalidDataException("Vendor datasets are limited to 10 MB.");
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StreamReader(file.OpenRead());
        var lineNumber = 0;
        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            var columns = ParseCsvLine(line);
            if (columns.Count < 2) continue;
            var prefix = NormalizePrefix(columns[0]);
            var vendorStart = 1;
            if (prefix.Length != 6 && columns.Count >= 3)
            {
                prefix = NormalizePrefix(columns[1]);
                vendorStart = 2;
            }
            var vendor = string.Join(',', columns.Skip(vendorStart)).Trim();
            if (prefix.Length != 6 || string.IsNullOrWhiteSpace(vendor)) continue;
            if (lineNumber == 1 && (vendor.Contains("organization", StringComparison.OrdinalIgnoreCase)
                || vendor.Contains("vendor", StringComparison.OrdinalIgnoreCase))) continue;
            entries[prefix] = vendor;
            if (entries.Count > 100_000) throw new InvalidDataException("The selected vendor dataset contains too many entries.");
        }
        return new OuiVendorDatabase(entries);
    }

    private static string NormalizePrefix(string value) =>
        new string(value.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    private static IReadOnlyList<string> ParseCsvLine(string line)
    {
        var columns = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    current.Append('"');
                    index++;
                }
                else quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                columns.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(character);
        }
        columns.Add(current.ToString().Trim());
        return columns;
    }

    public string? Find(string? macAddress)
    {
        var prefix = MacAddress.OuiPrefix(macAddress);
        return prefix is not null && _vendors.TryGetValue(prefix, out var vendor) ? vendor : null;
    }
}
