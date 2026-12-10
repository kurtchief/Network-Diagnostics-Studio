using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using WpfButton = System.Windows.Controls.Button;

namespace Nds.Desktop;

public partial class MainWindow : Window
{
    private readonly DashboardViewModel _viewModel;
    private readonly Forms.NotifyIcon _trayIcon;
    private bool _isClosing;

    public MainWindow(DashboardViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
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
    }

    private void NavigateClick(object sender, RoutedEventArgs e)
    {
        if (sender is WpfButton { Tag: string index } && int.TryParse(index, out var selected))
            ContentTabs.SelectedIndex = selected;
        else if (sender is WpfButton { Tag: int numeric })
            ContentTabs.SelectedIndex = numeric;
    }

    private void IncidentsClick(object sender, RoutedEventArgs e) => ContentTabs.SelectedIndex = 1;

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
