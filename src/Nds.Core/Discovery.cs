using System.Net;

namespace Nds.Core;

public sealed record InterfaceAddress(string Address, int PrefixLength);

public sealed record NetworkAdapterSnapshot(string Id, string Name, string Description, string Type,
    string Status, string? MacAddress, IReadOnlyList<InterfaceAddress> Addresses,
    IReadOnlyList<string> Gateways, IReadOnlyList<string> DnsServers);

public sealed record RouteSnapshot(string DestinationPrefix, string NextHop, string InterfaceId,
    int Metric, string Protocol = "system");

public sealed record NeighborSnapshot(string IpAddress, string? MacAddress, string State,
    string InterfaceId);

public sealed record NetworkInventorySnapshot(DateTimeOffset CollectedAtUtc,
    IReadOnlyList<NetworkAdapterSnapshot> Adapters, IReadOnlyList<RouteSnapshot> Routes,
    IReadOnlyList<NeighborSnapshot> Neighbors, IReadOnlyList<string> Warnings);

public sealed record SubnetScanRequest(string InterfaceId, string Cidr, bool UserAuthorized,
    int MaximumHosts = 256, int MaximumConcurrency = 16, TimeSpan? Timeout = null)
{
    public SubnetScanRequest Validate()
    {
        if (string.IsNullOrWhiteSpace(InterfaceId)) throw new ArgumentException("Select a local network interface.", nameof(InterfaceId));
        if (!UserAuthorized) throw new InvalidOperationException("Confirm that you are authorized to discover devices on this local network.");
        if (MaximumHosts is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(MaximumHosts), "A discovery pass is limited to 256 addresses.");
        if (MaximumConcurrency is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(MaximumConcurrency), "Discovery concurrency must be between 1 and 32.");
        var timeout = Timeout ?? TimeSpan.FromMilliseconds(800);
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(2))
            throw new ArgumentOutOfRangeException(nameof(Timeout), "Discovery timeouts must be between zero and two seconds.");
        if (!CidrRange.TryParse(Cidr, out _))
            throw new FormatException("Enter an IPv4 CIDR range such as 192.168.1.0/24.");
        return this;
    }
}

public sealed record DiscoveredHost(string IpAddress, string? HostName, bool Responded,
    double? LatencyMs, string? ErrorCode = null, string? MacAddress = null, string? Manufacturer = null);

public readonly record struct CidrRange(uint Network, int PrefixLength)
{
    public uint AddressCount => PrefixLength == 0 ? uint.MaxValue : 1u << (32 - PrefixLength);
    public uint HostCount => PrefixLength < 31 ? AddressCount - 2 : AddressCount;
    public uint Mask => PrefixLength == 0 ? 0u : uint.MaxValue << (32 - PrefixLength);
    public uint LastAddress => Network | ~Mask;
    public string NetworkAddress => new IPAddress(ToBytes(Network)).ToString();
    public string Cidr => $"{NetworkAddress}/{PrefixLength}";

    public static bool TryParse(string? value, out CidrRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var parts = value.Trim().Split('/', StringSplitOptions.TrimEntries);
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork
            || !int.TryParse(parts[1], out var prefix) || prefix is < 0 or > 32)
            return false;
        var address = FromBytes(ip.GetAddressBytes());
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        range = new CidrRange(address & mask, prefix);
        return true;
    }

    public bool Contains(CidrRange other) => other.PrefixLength >= PrefixLength
        && other.Network >= Network && other.LastAddress <= LastAddress;

    public IEnumerable<IPAddress> GetHostAddresses()
    {
        if (HostCount > 256) throw new InvalidOperationException("Subnet enumeration is limited to 256 host addresses.");
        var first = Network;
        var last = LastAddress;
        if (PrefixLength < 31) { first++; last--; }
        for (var value = first; ; value++)
        {
            yield return new IPAddress(ToBytes(value));
            if (value == last) yield break;
        }
    }

    public static int PrefixFromMask(IPAddress mask)
    {
        if (mask.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
            throw new ArgumentException("An IPv4 mask is required.", nameof(mask));
        var bits = Convert.ToString(FromBytes(mask.GetAddressBytes()), 2).PadLeft(32, '0');
        var prefix = bits.TakeWhile(bit => bit == '1').Count();
        if (bits[prefix..].Contains('1')) throw new FormatException("The network mask is not contiguous.");
        return prefix;
    }

    private static uint FromBytes(byte[] bytes) => ((uint)bytes[0] << 24) | ((uint)bytes[1] << 16)
        | ((uint)bytes[2] << 8) | bytes[3];
    private static byte[] ToBytes(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}

public static class TopologyValidator
{
    public static IReadOnlyList<DeviceProfile> Validate(IEnumerable<DeviceProfile> source)
    {
        var devices = source?.ToArray() ?? throw new ArgumentNullException(nameof(source));
        var byId = new Dictionary<string, DeviceProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            if (string.IsNullOrWhiteSpace(device.Id) || string.IsNullOrWhiteSpace(device.Name)
                || string.IsNullOrWhiteSpace(device.Kind))
                throw new ArgumentException("Every device requires an ID, name, and type.");
            if (!byId.TryAdd(device.Id, device)) throw new ArgumentException($"Device ID '{device.Id}' is duplicated.");
            if (device.IpAddress is { Length: > 0 } ip && !IPAddress.TryParse(ip, out _))
                throw new FormatException($"Device '{device.Name}' has an invalid IP address.");
            if (device.MacAddress is { Length: > 0 } mac && !MacAddress.TryNormalize(mac, out _))
                throw new FormatException($"Device '{device.Name}' has an invalid MAC address.");
        }

        foreach (var device in devices)
            if (device.ParentId is { Length: > 0 } parent && (!byId.ContainsKey(parent) || parent.Equals(device.Id, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"Device '{device.Name}' references a missing or self parent.");

        foreach (var device in devices)
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = device;
            while (current.ParentId is { Length: > 0 } parent)
            {
                if (!visited.Add(current.Id)) throw new ArgumentException("Topology contains a parent cycle.");
                current = byId[parent];
                if (current.Id.Equals(device.Id, StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Topology contains a parent cycle.");
            }
        }
        return devices;
    }
}

public static class MacAddress
{
    public static bool TryNormalize(string? value, out string normalized)
    {
        var candidate = value ?? string.Empty;
        var hex = new string(candidate.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12 || candidate.Where(c => !Uri.IsHexDigit(c) && c is not (':' or '-' or '.')).Any())
        {
            normalized = string.Empty;
            return false;
        }
        normalized = string.Join(':', Enumerable.Range(0, 6).Select(index => hex.Substring(index * 2, 2).ToUpperInvariant()));
        return true;
    }

    public static string? OuiPrefix(string? address) => address is not null && TryNormalize(address, out var normalized)
        ? normalized[..8].Replace(":", string.Empty, StringComparison.Ordinal)
        : null;
}
