using System.Text.Json;
using System.Windows;
using Nds.Core;
using Nds.Integrations;
using Nds.Storage;

namespace Nds.Desktop;

public partial class UniFiSettingsDialog : Window
{
    private const string ConfigurationKey = "integration.unifi.local.v1";
    private readonly SqliteEventStore _store;
    private readonly IUniFiCredentialStore _credentialStore;
    private bool _busy;

    public UniFiSettingsDialog(SqliteEventStore store, IUniFiCredentialStore credentialStore)
    {
        InitializeComponent();
        _store = store;
        _credentialStore = credentialStore;
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            var json = await _store.GetConfigurationAsync(ConfigurationKey);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var saved = JsonSerializer.Deserialize<SavedUniFiSettings>(json);
                if (saved is not null)
                {
                    ConsoleAddressBox.Text = saved.ConsoleAddress;
                    SiteBox.Text = saved.SiteId;
                }
            }

            ApiKeyBox.Password = await _credentialStore.GetApiKeyAsync() ?? string.Empty;
            ConnectionStatusText.Text = string.IsNullOrWhiteSpace(ApiKeyBox.Password)
                ? "No API key is stored. Create one in UniFi Network > Integrations."
                : "Saved API key found in this Windows user's Credential Manager.";
        }
        catch (Exception ex)
        {
            ConnectionStatusText.Text = $"Saved integration settings could not be loaded: {ex.Message}";
        }
    }

    private async void TestConnectionClick(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var apiKey = await GetApiKeyAsync();
            using var client = new UniFiNetworkClient(GetOptions(), apiKey);
            var (application, sites) = await client.TestConnectionAsync();
            var configuredSiteId = SiteBox.SelectedItem is UniFiSite previous ? previous.Id : SiteBox.Text.Trim();
            SiteBox.ItemsSource = sites;
            var selected = sites.FirstOrDefault(site => string.Equals(site.Id, configuredSiteId, StringComparison.OrdinalIgnoreCase));
            if (selected is null && sites.Count > 0) selected = sites[0];
            if (selected is not null) SiteBox.SelectedItem = selected;

            var version = string.IsNullOrWhiteSpace(application.NetworkVersion) ? "version not reported" : $"Network {application.NetworkVersion}";
            ConnectionStatusText.Text = $"Connected to {version}. Found {sites.Count} local site(s).";
        });
    }

    private async void RefreshInventoryClick(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var options = GetOptions();
            var siteId = GetSelectedSiteId();
            if (!Guid.TryParse(siteId, out _))
                throw new ArgumentException("Load sites and select a site before refreshing inventory.");

            var apiKey = await GetApiKeyAsync();
            using var client = new UniFiNetworkClient(options, apiKey);
            var application = await client.GetApplicationInfoAsync();
            var devices = await client.GetAdoptedDevicesAsync(siteId);
            var clients = await client.GetConnectedClientsAsync(siteId);
            var wans = await client.GetWanInterfacesAsync(siteId);
            var collectedUtc = DateTimeOffset.UtcNow;

            DevicesGrid.ItemsSource = devices;
            ClientsGrid.ItemsSource = clients;
            WansGrid.ItemsSource = wans;
            LastRefreshText.Text = $"Read {devices.Count} device(s), {clients.Count} connected client(s), and {wans.Count} WAN interface definition(s) at {collectedUtc.ToLocalTime():MMM d, HH:mm:ss} local time.";

            if (SaveSnapshotBox.IsChecked == true)
            {
                var payload = JsonSerializer.Serialize(new
                {
                    source = "UniFi Network Integration API",
                    siteId,
                    collectedUtc,
                    networkVersion = application.NetworkVersion,
                    devices,
                    clients,
                    wanInterfaces = wans
                });
                await _store.SaveDiagnosticAsync(new DiagnosticRecord(Guid.NewGuid(), null, "unifi-inventory",
                    collectedUtc, "UniFi Network Integration API (local)", payload));
            }

            ConnectionStatusText.Text = "Inventory refreshed from the local console. Device state is reported by UniFi; WAN entries are interface definitions, not live health measurements.";
        });
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        await RunBusyAsync(async () =>
        {
            var options = GetOptions();
            var siteId = GetSelectedSiteId();
            if (!Guid.TryParse(siteId, out _))
                throw new ArgumentException("Select a site returned by the UniFi API before saving.");

            var apiKey = await GetApiKeyAsync();
            var oldKey = await _credentialStore.GetApiKeyAsync();
            var settings = new SavedUniFiSettings(options.ConsoleUri.ToString().TrimEnd('/'), siteId);
            await _credentialStore.SetApiKeyAsync(apiKey);
            try
            {
                await _store.SaveConfigurationAsync(ConfigurationKey, JsonSerializer.Serialize(settings));
            }
            catch
            {
                if (string.IsNullOrWhiteSpace(oldKey)) await _credentialStore.DeleteApiKeyAsync();
                else await _credentialStore.SetApiKeyAsync(oldKey);
                throw;
            }

            ApiKeyBox.Password = apiKey;
            ConnectionStatusText.Text = "Settings saved. The API key is stored in this Windows user's Credential Manager.";
        });
    }

    private async void DisconnectClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.MessageBox.Show(this, "Remove the saved UniFi address, site, and API key?", "Disconnect UniFi",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        await RunBusyAsync(async () =>
        {
            await _credentialStore.DeleteApiKeyAsync();
            await _store.SaveConfigurationAsync(ConfigurationKey, string.Empty);
            ConsoleAddressBox.Clear();
            ApiKeyBox.Clear();
            SiteBox.ItemsSource = null;
            SiteBox.Text = string.Empty;
            DevicesGrid.ItemsSource = null;
            ClientsGrid.ItemsSource = null;
            WansGrid.ItemsSource = null;
            LastRefreshText.Text = "No inventory loaded";
            ConnectionStatusText.Text = "UniFi integration disconnected.";
        });
    }

    private UniFiNetworkOptions GetOptions()
    {
        var value = ConsoleAddressBox.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var consoleUri))
            throw new ArgumentException("Enter the local console HTTPS address, such as https://192.168.1.1.");
        return new UniFiNetworkOptions(consoleUri).Validate();
    }

    private string GetSelectedSiteId() => SiteBox.SelectedItem is UniFiSite site ? site.Id : SiteBox.Text.Trim();

    private async Task<string> GetApiKeyAsync()
    {
        string? apiKey = ApiKeyBox.Password;
        if (string.IsNullOrWhiteSpace(apiKey)) apiKey = await _credentialStore.GetApiKeyAsync();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new UniFiApiException(UniFiFailureKind.MissingCredential, "Create or enter a UniFi Network API key first.");
        return apiKey;
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        UpdateBusyState();
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            ConnectionStatusText.Text = ex is UniFiApiException apiError
                ? apiError.Message
                : ex.Message;
        }
        finally
        {
            _busy = false;
            UpdateBusyState();
        }
    }

    private void UpdateBusyState()
    {
        TestConnectionButton.IsEnabled = !_busy;
        RefreshButton.IsEnabled = !_busy;
        SaveButton.IsEnabled = !_busy;
        DisconnectButton.IsEnabled = !_busy;
    }

    private sealed record SavedUniFiSettings(string ConsoleAddress, string SiteId);
}

