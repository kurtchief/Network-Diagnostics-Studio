using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Nds.Core;
using Nds.Diagnostics;
using Nds.Integrations;
using Nds.Storage;
using Forms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;

namespace Nds.Desktop;

public partial class MainWindow : Window
{
    private readonly DashboardViewModel _viewModel;
    private readonly TopologyViewModel _topologyViewModel;
    private readonly SqliteEventStore _store;
    private readonly IUniFiCredentialStore _uniFiCredentialStore;
    private readonly INetworkInventorySource _networkInventory;
    private readonly IWifiSnapshotProvider _wifiSnapshot;
    private readonly AuthorizedPortScanner _portScanner;
    private readonly Iperf3Client _iperf3;
    private readonly PktmonPacketCaptureService _packetCapture;
    private readonly Forms.NotifyIcon _trayIcon;
    private bool _isClosing;

    public MainWindow(DashboardViewModel viewModel, TopologyViewModel topologyViewModel, SqliteEventStore store,
        IUniFiCredentialStore uniFiCredentialStore, INetworkInventorySource networkInventory,
        IWifiSnapshotProvider wifiSnapshot, AuthorizedPortScanner portScanner, Iperf3Client iperf3,
        PktmonPacketCaptureService packetCapture)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _topologyViewModel = topologyViewModel;
        _store = store;
        _uniFiCredentialStore = uniFiCredentialStore;
        _networkInventory = networkInventory;
        _wifiSnapshot = wifiSnapshot;
        _portScanner = portScanner;
        _iperf3 = iperf3;
        _packetCapture = packetCapture;
        DataContext = viewModel;
        TopologyTab.DataContext = topologyViewModel;
        _trayIcon = CreateTrayIcon();
        StateChanged += WindowStateChanged;
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        try { await _viewModel.InitializeAsync(); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Local monitoring data could not be opened.\n\n{ex.Message}",
                "Storage unavailable", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        await _topologyViewModel.InitializeAsync();
    }

    private void NavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: string index } && int.TryParse(index, out var selected))
            ContentTabs.SelectedIndex = selected;
        else if (sender is WpfButton { Tag: int numeric })
            ContentTabs.SelectedIndex = numeric;
    }

    private void IncidentsClick(object sender, RoutedEventArgs e) => ContentTabs.SelectedIndex = 1;

    private void UniFiSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new UniFiSettingsDialog(_store, _uniFiCredentialStore) { Owner = this };
        dialog.ShowDialog();
    }

    private void HitronSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new HitronSettingsDialog(_store) { Owner = this };
        dialog.ShowDialog();
    }

    private void AdvancedToolsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AdvancedToolsDialog(_networkInventory, _wifiSnapshot, _portScanner, _iperf3, _packetCapture)
        {
            Owner = this
        };
        dialog.ShowDialog();
    }

    private async void TrustAgentClick(object sender, RoutedEventArgs e)
    {
        var dialog = new TrustAgentDialog { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            await _viewModel.TrustAgentAsync(dialog.AgentId, dialog.AgentName, dialog.CertificateThumbprint,
                dialog.ConnectionType, dialog.AccessPointId, dialog.TopologySegment);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Agent was not trusted", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RevokeAgentClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedAgentRow is not { } selected)
        {
            System.Windows.MessageBox.Show(this, "Select an enrolled agent first.", "Agent management", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (System.Windows.MessageBox.Show(this,
                $"Remove trust for {selected.Name}? Future telemetry from its certificate will be rejected. Existing samples remain stored.",
                "Revoke agent trust", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await _viewModel.RevokeSelectedAgentAsync();
    }

    private async void LoadVendorDatasetClick(object sender, RoutedEventArgs e)
    {
        using var dialog = new Forms.OpenFileDialog
        {
            Title = "Select a user-supplied MAC vendor CSV",
            Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != Forms.DialogResult.OK) return;
        try { await _topologyViewModel.LoadVendorDatasetAsync(dialog.FileName); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Vendor dataset could not be loaded", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void AddDeviceClick(object sender, RoutedEventArgs e) => await EditDeviceAsync(null);

    private async void EditDeviceClick(object sender, RoutedEventArgs e)
    {
        if (DevicesGrid.SelectedItem is DeviceProfile selected) await EditDeviceAsync(selected);
        else System.Windows.MessageBox.Show(this, "Select a device to edit.", "Topology", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private async Task EditDeviceAsync(DeviceProfile? existing)
    {
        var dialog = new AddDeviceDialog(_topologyViewModel.Devices.ToArray(), existing) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Device is null) return;
        try { await _topologyViewModel.SaveDeviceAsync(dialog.Device); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Device was not saved", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RemoveDeviceClick(object sender, RoutedEventArgs e)
    {
        if (DevicesGrid.SelectedItem is not DeviceProfile selected)
        {
            System.Windows.MessageBox.Show(this, "Select a device to remove.", "Topology", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (System.Windows.MessageBox.Show(this, $"Remove {selected.Name} from the local topology?", "Remove device",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await _topologyViewModel.DeleteDeviceAsync(selected); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Device was not removed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void ExportIncidentClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedIncident is not { } incident)
        {
            System.Windows.MessageBox.Show(this, "Select an incident to export.", "Incident report", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var format = (sender as WpfButton)?.Tag as string;
        if (format is not ("csv" or "json" or "html" or "pdf")) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export incident report",
            FileName = $"incident-{incident.Id:N}.{format}",
            DefaultExt = $".{format}",
            AddExtension = true,
            OverwritePrompt = true,
            Filter = format.ToUpperInvariant() + " report (*." + format + ")|*." + format + "|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var report = await IncidentReportExporter.CreateAsync(incident, _store);
            switch (format)
            {
                case "csv": await IncidentReportExporter.ExportCsvAsync(report, dialog.FileName); break;
                case "json": await IncidentReportExporter.ExportJsonAsync(report, dialog.FileName); break;
                case "html": await IncidentReportExporter.ExportHtmlAsync(report, dialog.FileName); break;
                case "pdf": await IncidentReportExporter.ExportPdfAsync(report, dialog.FileName); break;
            }
            System.Windows.MessageBox.Show(this, $"Report saved to:\n{dialog.FileName}", "Incident report exported",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Incident report could not be exported", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void AddTargetClick(object sender, RoutedEventArgs e)
    {
        var dialog = new AddTargetDialog { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Target is null) return;
        try { await _viewModel.AddTargetAsync(dialog.Target); }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Target was not added", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ThemeClick(object sender, RoutedEventArgs e)
    {
        var light = _viewModel.ThemeName == "Dark";
        _viewModel.ThemeName = light ? "Light" : "Dark";
        var colors = light
            ? new Dictionary<string, string>
            {
                ["WindowBrush"] = "#F1F5F9", ["SidebarBrush"] = "#FFFFFF", ["SurfaceBrush"] = "#FFFFFF",
                ["SurfaceAltBrush"] = "#EEF3F8", ["TextBrush"] = "#142133", ["MutedBrush"] = "#607084",
                ["AccentBrush"] = "#087DAF", ["SuccessBrush"] = "#0F8A63", ["DangerBrush"] = "#C93A50",
                ["BorderBrush"] = "#D8E1EB", ["GridBrush"] = "#DCE5EE"
            }
            : new Dictionary<string, string>
            {
                ["WindowBrush"] = "#0B1220", ["SidebarBrush"] = "#0E1829", ["SurfaceBrush"] = "#111F34",
                ["SurfaceAltBrush"] = "#16263D", ["TextBrush"] = "#F0F5FC", ["MutedBrush"] = "#92A4BC",
                ["AccentBrush"] = "#57C7FF", ["SuccessBrush"] = "#35D399", ["DangerBrush"] = "#FB7185",
                ["BorderBrush"] = "#20324A", ["GridBrush"] = "#24364C"
            };
        foreach (var color in colors)
            System.Windows.Application.Current.Resources[color.Key] = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color.Value));
    }

    private async void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isClosing) return;
        e.Cancel = true;
        _isClosing = true;
        await _viewModel.DisposeAsync();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        Close();
    }

    private void WindowStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) return;
        Hide();
        _trayIcon.ShowBalloonTip(1800, "Network Diagnostics Studio", "Monitoring continues in the system tray.", Forms.ToolTipIcon.Info);
    }

    private Forms.NotifyIcon CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show dashboard", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Start monitoring", null, (_, _) => _viewModel.StartCommand.Execute(null));
        menu.Items.Add("Pause monitoring", null, (_, _) => _viewModel.StopCommand.Execute(null));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Close());
        var icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Network Diagnostics Studio",
            ContextMenuStrip = menu,
            Visible = true
        };
        icon.DoubleClick += (_, _) => RestoreFromTray();
        return icon;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }
}
