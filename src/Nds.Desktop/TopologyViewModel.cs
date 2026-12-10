using System.Collections.ObjectModel;
using System.Net;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Storage;

namespace Nds.Desktop;

public sealed class TopologyViewModel : ObservableObject
{
    private const int ScanHostLimit = 256;
    private readonly NetworkInventoryService _inventoryService;
    private readonly SubnetDiscoveryService _discoveryService;
    private readonly SqliteEventStore _store;
    private OuiVendorDatabase? _vendors;
    private CancellationTokenSource? _scanCancellation;
    private NetworkAdapterSnapshot? _selectedAdapter;
    private string _scanCidrText = string.Empty;
    private bool _userAuthorizedScan;
    private bool _isScanning;
    private string _statusText = "Refresh to load local adapter, route and neighbor details.";

    public TopologyViewModel(NetworkInventoryService inventoryService, SubnetDiscoveryService discoveryService,
        SqliteEventStore store)
    {
        _inventoryService = inventoryService;
        _discoveryService = discoveryService;
        _store = store;
        RefreshCommand = new AsyncCommand(() => RefreshAsync());
        ScanCommand = new AsyncCommand(() => ScanAsync(), () => SelectedAdapter is not null && UserAuthorizedScan && !IsScanning);
        CancelScanCommand = new RelayCommand(_ => _scanCancellation?.Cancel(), _ => IsScanning);
    }

    public ObservableCollection<NetworkAdapterSnapshot> Adapters { get; } = [];
    public ObservableCollection<RouteSnapshot> Routes { get; } = [];
    public ObservableCollection<NeighborSnapshot> Neighbors { get; } = [];
    public ObservableCollection<DeviceProfile> Devices { get; } = [];
    public ObservableCollection<DiscoveredHost> ScanResults { get; } = [];
    public IReadOnlyList<DeviceProfile> DeviceProfiles => Devices.ToArray();
    public AsyncCommand RefreshCommand { get; }
    public AsyncCommand ScanCommand { get; }
    public RelayCommand CancelScanCommand { get; }
    public NetworkInventorySnapshot? Inventory { get; private set; }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }
    public int VendorCount => _vendors?.Count ?? 0;
    public bool IsScanning
    {
        get => _isScanning;
        private set
        {
            if (!Set(ref _isScanning, value)) return;
            ScanCommand.NotifyCanExecuteChanged();
            CancelScanCommand.NotifyCanExecuteChanged();
        }
    }
    public bool UserAuthorizedScan
    {
        get => _userAuthorizedScan;
        set { if (Set(ref _userAuthorizedScan, value)) ScanCommand.NotifyCanExecuteChanged(); }
    }
    public string ScanCidrText { get => _scanCidrText; set => Set(ref _scanCidrText, value); }
    public NetworkAdapterSnapshot? SelectedAdapter
    {
        get => _selectedAdapter;
        set
        {
            if (!Set(ref _selectedAdapter, value)) return;
            if (value is not null) ScanCidrText = GetSuggestedCidr(value) ?? string.Empty;
            ScanCommand.NotifyCanExecuteChanged();
            Raise(nameof(SelectedAdapterDescription));
        }
    }
    public string SelectedAdapterDescription => SelectedAdapter is null ? "Select an active local adapter."
        : $"{SelectedAdapter.Name} · {SelectedAdapter.Status} · {string.Join(", ", SelectedAdapter.Addresses.Select(address => $"{address.Address}/{address.PrefixLength}"))} · MAC {SelectedAdapter.MacAddress ?? "unavailable"} · Gateway {string.Join(", ", SelectedAdapter.Gateways)} · DNS {string.Join(", ", SelectedAdapter.DnsServers)}";

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var saved = await _store.GetDevicesAsync(cancellationToken);
        TopologyValidator.Validate(saved);
        Devices.Clear();
        foreach (var device in saved) Devices.Add(device);
        Raise(nameof(DeviceProfiles));
        await RefreshAsync(cancellationToken);
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            Inventory = await _inventoryService.CaptureAsync(cancellationToken);
            Adapters.Clear();
            foreach (var adapter in Inventory.Adapters) Adapters.Add(adapter);
            Routes.Clear();
            foreach (var route in Inventory.Routes) Routes.Add(route);
            Neighbors.Clear();
            foreach (var neighbor in Inventory.Neighbors) Neighbors.Add(neighbor);
            if (SelectedAdapter is null || !Adapters.Any(adapter => adapter.Id == SelectedAdapter.Id))
                SelectedAdapter = Adapters.FirstOrDefault(adapter => adapter.Status == "Up" && adapter.Type != "Loopback"
                    && adapter.Addresses.Any(address => IPAddress.TryParse(address.Address, out var ip)
                        && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                    ?? Adapters.FirstOrDefault(adapter => adapter.Status == "Up" && adapter.Addresses.Count > 0)
                    ?? Adapters.FirstOrDefault();
            StatusText = Inventory.Warnings.Count == 0
                ? $"Inventory refreshed at {Inventory.CollectedAtUtc.ToLocalTime():HH:mm:ss}. Local interface and neighbor data only."
                : string.Join(" ", Inventory.Warnings);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) { StatusText = $"Local inventory is unavailable: {ex.Message}"; }
    }

    public async Task LoadVendorDatasetAsync(string path, CancellationToken cancellationToken = default)
    {
        _vendors = await OuiVendorDatabase.LoadCsvAsync(path, cancellationToken);
        Raise(nameof(VendorCount));
        var updates = new List<DeviceProfile>();
        foreach (var device in Devices.Where(device => string.IsNullOrWhiteSpace(device.Manufacturer) && device.MacAddress is not null))
        {
            var vendor = _vendors.Find(device.MacAddress);
            if (vendor is null) continue;
            var updated = device with { Manufacturer = vendor };
            updates.Add(updated);
            await _store.SaveDeviceAsync(updated, cancellationToken);
        }
        foreach (var device in updates) ReplaceDevice(device);
        StatusText = $"Loaded {VendorCount:N0} OUI entries from the selected local dataset.";
    }

    public async Task SaveDeviceAsync(DeviceProfile device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        var updated = device with
        {
            IpAddress = string.IsNullOrWhiteSpace(device.IpAddress) ? null : device.IpAddress.Trim(),
            MacAddress = string.IsNullOrWhiteSpace(device.MacAddress) ? null : device.MacAddress.Trim(),
            ParentId = string.IsNullOrWhiteSpace(device.ParentId) ? null : device.ParentId.Trim(),
            TopologySegment = string.IsNullOrWhiteSpace(device.TopologySegment) ? null : device.TopologySegment.Trim()
        };
        if (updated.MacAddress is not null)
        {
            if (!MacAddress.TryNormalize(updated.MacAddress, out var normalizedMac)) throw new FormatException("The device MAC address is invalid.");
            updated = updated with { MacAddress = normalizedMac };
        }
        if (updated.IpAddress is not null)
        {
            if (!IPAddress.TryParse(updated.IpAddress, out var parsedIp)) throw new FormatException("The device IP address is invalid.");
            updated = updated with { IpAddress = parsedIp.ToString() };
        }
        var all = Devices.Where(existing => !existing.Id.Equals(updated.Id, StringComparison.OrdinalIgnoreCase)).Append(updated).ToArray();
        TopologyValidator.Validate(all);
        if (_vendors is not null && updated.Manufacturer is null && updated.MacAddress is not null)
            updated = updated with { Manufacturer = _vendors.Find(updated.MacAddress) };
        await _store.SaveDeviceAsync(updated, cancellationToken);
        ReplaceDevice(updated);
        StatusText = $"Saved {updated.Name} to the local topology.";
    }

    public async Task DeleteDeviceAsync(DeviceProfile device, CancellationToken cancellationToken = default)
    {
        if (await _store.DeleteDeviceAsync(device.Id, cancellationToken))
        {
            Devices.Remove(device);
            Raise(nameof(DeviceProfiles));
            StatusText = $"Removed {device.Name} from the local topology.";
        }
    }

    private async Task ScanAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedAdapter is null) return;
        IsScanning = true;
        ScanResults.Clear();
        using var scanCancellation = new CancellationTokenSource();
        _scanCancellation = scanCancellation;
        try
        {
            var request = new SubnetScanRequest(SelectedAdapter.Id, ScanCidrText, UserAuthorizedScan,
                ScanHostLimit, 16, TimeSpan.FromMilliseconds(800));
            StatusText = $"Performing opt-in ICMP discovery of {ScanCidrText}. No ports are scanned.";
            var results = await _discoveryService.ScanAsync(request, scanCancellation.Token);
            foreach (var result in results)
            {
                var host = result with { Manufacturer = _vendors?.Find(result.MacAddress) };
                ScanResults.Add(host);
                if (!host.Responded) continue;
                await UpsertDiscoveredDeviceAsync(host, scanCancellation.Token);
            }
            StatusText = $"Checked {results.Count} local addresses; {results.Count(host => host.Responded)} responded to ICMP. Results are discovery hints, not a complete device inventory.";
        }
        catch (OperationCanceledException) when (scanCancellation.IsCancellationRequested)
        {
            StatusText = "Local discovery was cancelled.";
        }
        catch (Exception ex) { StatusText = $"Local discovery could not run: {ex.Message}"; }
        finally
        {
            _scanCancellation = null;
            IsScanning = false;
        }
    }

    private async Task UpsertDiscoveredDeviceAsync(DiscoveredHost host, CancellationToken cancellationToken)
    {
        var existing = Devices.FirstOrDefault(device => string.Equals(device.IpAddress, host.IpAddress, StringComparison.OrdinalIgnoreCase));
        var device = existing is null
            ? new DeviceProfile($"discovery-{host.IpAddress}", host.HostName ?? host.IpAddress, "network-device",
                TopologySegment: SelectedAdapter?.Name, IsManuallyAdded: false, IpAddress: host.IpAddress,
                MacAddress: host.MacAddress, Manufacturer: host.Manufacturer, ConnectionType: SelectedAdapter?.Type,
                IsDiscovered: true)
            : existing with
            {
                MacAddress = existing.MacAddress ?? host.MacAddress,
                Manufacturer = existing.Manufacturer ?? host.Manufacturer,
                Name = existing.IsManuallyAdded ? existing.Name : host.HostName ?? existing.Name,
                ConnectionType = existing.ConnectionType ?? SelectedAdapter?.Type,
                IsDiscovered = true
            };
        var all = Devices.Where(item => !item.Id.Equals(device.Id, StringComparison.OrdinalIgnoreCase)).Append(device).ToArray();
        TopologyValidator.Validate(all);
        await _store.SaveDeviceAsync(device, cancellationToken);
        ReplaceDevice(device);
    }

    private void ReplaceDevice(DeviceProfile device)
    {
        var index = -1;
        for (var current = 0; current < Devices.Count; current++)
            if (Devices[current].Id.Equals(device.Id, StringComparison.OrdinalIgnoreCase)) { index = current; break; }
        if (index >= 0) Devices[index] = device;
        else Devices.Add(device);
        Raise(nameof(DeviceProfiles));
    }

    private static string? GetSuggestedCidr(NetworkAdapterSnapshot adapter)
    {
        foreach (var address in adapter.Addresses)
            if (CidrRange.TryParse($"{address.Address}/{address.PrefixLength}", out var range)
                && IPAddress.TryParse(address.Address, out var parsed)
                && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return range.Cidr;
        return null;
    }
}
