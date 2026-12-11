using System.ComponentModel;
using System.Globalization;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Nds.Core;
using Nds.Diagnostics;
using WpfButton = System.Windows.Controls.Button;
using WpfMessageBox = System.Windows.MessageBox;
using WpfSaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace Nds.Desktop;

public partial class AdvancedToolsDialog : Window
{
    private readonly INetworkInventorySource _inventory;
    private readonly IWifiSnapshotProvider _wifi;
    private readonly AuthorizedPortScanner _portScanner;
    private readonly Iperf3Client _iperf;
    private readonly PktmonPacketCaptureService _packetCapture;
    private CancellationTokenSource? _portScanCancellation;
    private CancellationTokenSource? _iperfCancellation;
    private CancellationTokenSource? _captureCancellation;

    public AdvancedToolsDialog(INetworkInventorySource inventory, IWifiSnapshotProvider wifi,
        AuthorizedPortScanner portScanner, Iperf3Client iperf, PktmonPacketCaptureService packetCapture)
    {
        InitializeComponent();
        _inventory = inventory;
        _wifi = wifi;
        _portScanner = portScanner;
        _iperf = iperf;
        _packetCapture = packetCapture;

        InterfacePicker.ItemsSource = _inventory.GetAdapters()
            .Where(adapter => string.Equals(adapter.Status, "Up", StringComparison.OrdinalIgnoreCase))
            .Select(adapter => new InterfaceOption(adapter.Id, $"{adapter.Name} · {adapter.Description}"))
            .ToArray();
        if (InterfacePicker.Items.Count > 0) InterfacePicker.SelectedIndex = 0;
        var readiness = _packetCapture.CheckReadiness();
        CaptureReadiness.Text = readiness.Message;
        StartCaptureButton.IsEnabled = readiness.Available;
    }

    private async void RefreshWifiClick(object sender, RoutedEventArgs e)
    {
        WifiRefreshButtonState(false);
        try
        {
            var result = await new WifiConnectionAnalyzer(_wifi).AnalyzeAsync();
            var snapshot = result.Interface;
            var details = snapshot.Supported
                ? $"State: {Display(snapshot.State)}\nSSID: {Display(snapshot.Ssid)}\nBSSID: {Display(snapshot.Bssid)}\nSignal: {Display(snapshot.SignalPercent?.ToString(CultureInfo.InvariantCulture))}{(snapshot.SignalPercent is null ? string.Empty : "%")}\nChannel: {Display(snapshot.Channel?.ToString(CultureInfo.InvariantCulture))}"
                : Display(snapshot.Warning);
            WifiOutput.Text = $"Source: Windows WLAN interface provider\nCollected: {result.CollectedAtUtc:O}\n{result.Assessment}\n{details}";
        }
        catch (Exception ex)
        {
            WifiOutput.Text = $"Wi-Fi details are unavailable.\nSource: Windows WLAN interface provider\nCollected: {DateTimeOffset.UtcNow:O}\n{ex.Message}";
        }
        finally { WifiRefreshButtonState(true); }
    }

    private void WifiRefreshButtonState(bool enabled)
    {
        if (FindName("RefreshWifiButton") is WpfButton button) button.IsEnabled = enabled;
    }

    private async void ScanPortsClick(object sender, RoutedEventArgs e)
    {
        if (PortAuthorization.IsChecked != true)
        {
            ShowInfo("Select the authorization checkbox before checking local devices.", "Local TCP port checks");
            return;
        }
        if (InterfacePicker.SelectedValue is not string interfaceId)
        {
            ShowInfo("Choose an active local interface first.", "Local TCP port checks");
            return;
        }
        if (!TryParseAddresses(PortTargets.Text, out var targets, out var addressError))
        {
            PortOutput.Text = addressError ?? "Enter valid local addresses.";
            return;
        }
        if (!TryParsePorts(PortNumbers.Text, out var ports, out var portError))
        {
            PortOutput.Text = portError ?? "Enter valid TCP ports.";
            return;
        }

        var prompt = $"Check up to {targets.Length} address(es) and {ports.Length} TCP port(s) on the private subnet assigned to {interfaceId}?\n\nOnly proceed for systems you are authorized to test.";
        if (WpfMessageBox.Show(this, prompt, "Confirm local port checks", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        ScanPortsButton.IsEnabled = false;
        CancelPortScanButton.IsEnabled = true;
        _portScanCancellation = new CancellationTokenSource();
        PortOutput.Text = $"Checking {targets.Length * ports.Length} bounded TCP connection(s)…";
        try
        {
            var result = await _portScanner.ScanAsync(new PortScanRequest(interfaceId, targets, ports, UserAuthorized: true),
                _portScanCancellation.Token);
            var open = result.OpenPorts;
            string[] lines = open.Count == 0
                ? ["No open TCP ports responded to these checks."]
                : open.Select(item => $"{item.Address}:{item.Port} open ({item.ElapsedMs:F0} ms)").ToArray();
            PortOutput.Text = $"Source: local TCP connect checks on {interfaceId}\nCollected: {result.CollectedAtUtc:O}\nAttempts: {result.Observations.Count}\n{string.Join("\n", lines)}";
        }
        catch (OperationCanceledException)
        {
            PortOutput.Text = $"Local port checks were cancelled.\nSource: local TCP connect checks\nCollected: {DateTimeOffset.UtcNow:O}";
        }
        catch (Exception ex)
        {
            PortOutput.Text = $"Local port checks did not complete.\nSource: local TCP connect checks\nCollected: {DateTimeOffset.UtcNow:O}\n{ex.Message}";
        }
        finally
        {
            _portScanCancellation.Dispose();
            _portScanCancellation = null;
            CancelPortScanButton.IsEnabled = false;
            ScanPortsButton.IsEnabled = true;
        }
    }

    private void CancelPortScanClick(object sender, RoutedEventArgs e) => _portScanCancellation?.Cancel();

    private async void RunIperfClick(object sender, RoutedEventArgs e)
    {
        if (IperfAuthorization.IsChecked != true)
        {
            ShowInfo("Select the authorization checkbox before sending test traffic.", "iPerf3 throughput test");
            return;
        }
        if (!int.TryParse(IperfPort.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || !int.TryParse(IperfDuration.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var duration)
            || !int.TryParse(IperfBitrate.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var bitrate))
        {
            IperfOutput.Text = "Port, duration and rate limit must be whole numbers.";
            return;
        }
        Iperf3Request request;
        try
        {
            request = new Iperf3Request(IperfServer.Text.Trim(), port, duration, bitrate,
                UserAuthorized: true, Executable: IperfExecutable.Text.Trim()).Validate();
        }
        catch (Exception ex)
        {
            IperfOutput.Text = ex.Message;
            return;
        }

        if (WpfMessageBox.Show(this,
                $"Send one TCP test stream to {request.Server}:{request.Port}, limited to {request.BitrateLimitMbps} Mbps for at most {request.DurationSeconds} seconds? This creates real network traffic.",
                "Confirm iPerf3 test", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        RunIperfButton.IsEnabled = false;
        CancelIperfButton.IsEnabled = true;
        _iperfCancellation = new CancellationTokenSource();
        IperfOutput.Text = $"Running one bounded TCP test to {request.Server}:{request.Port}…";
        try
        {
            var result = await _iperf.RunAsync(request, _iperfCancellation.Token);
            var rates = result.Succeeded
                ? $"Sent: {FormatRate(result.SentBitsPerSecond)}\nReceived: {FormatRate(result.ReceivedBitsPerSecond)}"
                : result.Error;
            IperfOutput.Text = $"Source: operator-installed iPerf3 client\nCollected: {result.CollectedAtUtc:O}\nTarget: {result.Server}:{result.Port}\n{rates}";
        }
        catch (OperationCanceledException)
        {
            IperfOutput.Text = $"The iPerf3 process was cancelled.\nSource: operator-installed iPerf3 client\nCollected: {DateTimeOffset.UtcNow:O}";
        }
        catch (Exception ex)
        {
            IperfOutput.Text = $"The iPerf3 test did not complete.\nSource: operator-installed iPerf3 client\nCollected: {DateTimeOffset.UtcNow:O}\n{ex.Message}";
        }
        finally
        {
            _iperfCancellation.Dispose();
            _iperfCancellation = null;
            CancelIperfButton.IsEnabled = false;
            RunIperfButton.IsEnabled = true;
        }
    }

    private void CancelIperfClick(object sender, RoutedEventArgs e) => _iperfCancellation?.Cancel();

    private async void StartCaptureClick(object sender, RoutedEventArgs e)
    {
        if (CaptureAuthorization.IsChecked != true)
        {
            ShowInfo("Select the authorization checkbox before starting packet capture.", "Windows packet trace");
            return;
        }
        var selectedDuration = CaptureDuration.SelectedItem as ComboBoxItem;
        if (selectedDuration?.Tag is not string secondsText || !int.TryParse(secondsText, NumberStyles.None,
                CultureInfo.InvariantCulture, out var duration))
        {
            CaptureOutput.Text = "Choose a packet capture duration from 5 to 30 seconds.";
            return;
        }
        var dialog = new WpfSaveFileDialog
        {
            Title = "Save the packet trace",
            FileName = $"network-trace-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.etl",
            DefaultExt = ".etl",
            AddExtension = true,
            OverwritePrompt = false,
            CheckPathExists = true,
            Filter = "Windows Packet Monitor trace (*.etl)|*.etl"
        };
        if (dialog.ShowDialog(this) != true) return;
        if (WpfMessageBox.Show(this,
                $"Start a {duration}-second NIC packet capture and save up to 64 MB to:\n{dialog.FileName}\n\nPacket snapshots can contain sensitive traffic. The app will stop only the session it starts.",
                "Confirm packet capture", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        StartCaptureButton.IsEnabled = false;
        CancelCaptureButton.IsEnabled = true;
        CaptureOutput.Text = "Starting the bounded Windows Packet Monitor capture…";
        _captureCancellation = new CancellationTokenSource();
        try
        {
            var result = await _packetCapture.CaptureAsync(
                new PacketCaptureRequest(dialog.FileName, duration, UserAuthorized: true), _captureCancellation.Token);
            CaptureOutput.Text = $"Source: Windows pktmon\nStarted: {result.StartedAtUtc:O}\nStopped: {result.Stopped}\nCancelled: {result.Cancelled}\nFile: {result.OutputPath}\n{result.Error ?? "Capture completed. Review the ETL locally before sharing."}";
        }
        catch (OperationCanceledException)
        {
            CaptureOutput.Text = $"Capture was cancelled before it started.\nSource: Windows pktmon\nTime: {DateTimeOffset.UtcNow:O}";
        }
        catch (Exception ex)
        {
            CaptureOutput.Text = $"Packet capture did not complete.\nSource: Windows pktmon\nTime: {DateTimeOffset.UtcNow:O}\n{ex.Message}";
        }
        finally
        {
            _captureCancellation.Dispose();
            _captureCancellation = null;
            CancelCaptureButton.IsEnabled = false;
            StartCaptureButton.IsEnabled = _packetCapture.CheckReadiness().Available;
        }
    }

    private void CancelCaptureClick(object sender, RoutedEventArgs e) => _captureCancellation?.Cancel();
    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    private void DialogClosing(object? sender, CancelEventArgs e)
    {
        if (_portScanCancellation is null && _iperfCancellation is null && _captureCancellation is null) return;
        e.Cancel = true;
        _portScanCancellation?.Cancel();
        _iperfCancellation?.Cancel();
        _captureCancellation?.Cancel();
    }

    private static bool TryParseAddresses(string value, out string[] addresses, out string? error)
    {
        addresses = value.Split([',', ';', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        error = null;
        if (addresses.Length is < 1 or > 64 || addresses.Any(address => !IPAddress.TryParse(address, out var parsed)
                || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork))
        {
            error = "Enter 1–64 literal IPv4 target addresses.";
            return false;
        }
        if (addresses.Distinct(StringComparer.OrdinalIgnoreCase).Count() != addresses.Length)
        {
            error = "Remove duplicate target addresses.";
            return false;
        }
        return true;
    }

    private static bool TryParsePorts(string value, out int[] ports, out string? error)
    {
        var items = value.Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        ports = [];
        error = null;
        if (items.Length is < 1 or > 32 || items.Any(item => !int.TryParse(item, NumberStyles.None,
                CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535))
        {
            error = "Enter 1–32 TCP ports from 1 through 65535.";
            return false;
        }
        ports = items.Select(item => int.Parse(item, NumberStyles.None, CultureInfo.InvariantCulture)).ToArray();
        if (ports.Distinct().Count() != ports.Length)
        {
            error = "Remove duplicate ports.";
            return false;
        }
        return true;
    }

    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "Not reported" : value;
    private static string FormatRate(double? value) => value is null ? "Not reported" : $"{value.Value / 1_000_000d:F1} Mbps";
    private static void ShowInfo(string message, string title) =>
        WpfMessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);

    private sealed record InterfaceOption(string Id, string Name);
}
