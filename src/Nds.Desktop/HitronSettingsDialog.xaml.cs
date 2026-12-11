using System.Windows;
using System.Windows.Threading;
using Nds.Integrations;
using Nds.Storage;

namespace Nds.Desktop;

public partial class HitronSettingsDialog : Window
{
    private const string ConfigurationKey = "integration.hitron.ht-em4.v1";
    private readonly SqliteEventStore _store;
    private readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    private readonly CancellationTokenSource _windowCancellation = new();
    private bool _busy;

    public HitronSettingsDialog(SqliteEventStore store)
    {
        InitializeComponent();
        _store = store;
        _pollTimer.Tick += PollTimerTick;
    }

    private async void WindowLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ManagementAddressBox.Text = await _store.GetConfigurationAsync(ConfigurationKey) ?? string.Empty;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Saved management address could not be loaded: {ex.Message}";
        }
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        _pollTimer.Stop();
        _windowCancellation.Cancel();
    }

    private async void CheckAccessClick(object sender, RoutedEventArgs e) => await CheckAvailabilityAsync();

    private async void SaveAddressClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var options = GetOptions();
            await _store.SaveConfigurationAsync(ConfigurationKey, options.DeviceUri.ToString());
            StatusText.Text = "The local management address was saved. No check has been scheduled unless you enable it while this window is open.";
            CheckedAtText.Text = "Configuration saved locally; no device request was sent.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void AutoCheckChanged(object sender, RoutedEventArgs e)
    {
        if (AutoCheckBox.IsChecked == true)
        {
            _pollTimer.Start();
            await CheckAvailabilityAsync();
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    private async void PollTimerTick(object? sender, EventArgs e) => await CheckAvailabilityAsync();

    private async Task CheckAvailabilityAsync()
    {
        if (_busy) return;
        _busy = true;
        CheckButton.IsEnabled = false;
        SaveButton.IsEnabled = false;
        try
        {
            using var client = new HitronManagementClient(GetOptions());
            var check = await client.CheckAvailabilityAsync(_windowCancellation.Token);
            StatusText.Text = check.Summary;
            CheckedAtText.Text = $"Source: unauthenticated local GET · {check.DeviceAddress} · {check.CheckedAtUtc.ToLocalTime():MMM d, HH:mm:ss} local time";
        }
        catch (OperationCanceledException) when (_windowCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            CheckedAtText.Text = "No status result was saved.";
            if (AutoCheckBox.IsChecked == true && ex is ArgumentException)
            {
                AutoCheckBox.IsChecked = false;
                _pollTimer.Stop();
            }
        }
        finally
        {
            _busy = false;
            CheckButton.IsEnabled = true;
            SaveButton.IsEnabled = true;
        }
    }

    private HitronManagementOptions GetOptions()
    {
        var text = ManagementAddressBox.Text.Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
            throw new ArgumentException("Enter the local management page address, such as http://REV_A1000000 or a private IP address.");
        return new HitronManagementOptions(uri).Validate();
    }
}

