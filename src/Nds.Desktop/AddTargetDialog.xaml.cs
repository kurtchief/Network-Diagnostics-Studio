using System.Windows;
using System.Windows.Controls;
using Nds.Core;

namespace Nds.Desktop;

public partial class AddTargetDialog : Window
{
    public AddTargetDialog()
    {
        InitializeComponent();
        KindBox.ItemsSource = Enum.GetValues<ProbeKind>();
        RoleBox.ItemsSource = Enum.GetValues<TargetRole>();
        KindBox.SelectedItem = ProbeKind.Dns;
        RoleBox.SelectedItem = TargetRole.DnsResolver;
    }

    public MonitorTarget? Target { get; private set; }

    private void KindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (KindBox.SelectedItem is not ProbeKind kind || PortLabel is null) return;
        var isTcp = kind == ProbeKind.Tcp;
        PortLabel.Visibility = isTcp ? Visibility.Visible : Visibility.Collapsed;
        PortBox.Visibility = isTcp ? Visibility.Visible : Visibility.Collapsed;
        if (kind == ProbeKind.Icmp)
        {
            RoleBox.SelectedItem = TargetRole.PublicIp;
            HostBox.Text = "1.1.1.1";
        }
        else if (kind == ProbeKind.Dns)
        {
            RoleBox.SelectedItem = TargetRole.DnsResolver;
            HostBox.Text = "cloudflare-dns.com";
        }
        else if (kind == ProbeKind.Https)
        {
            RoleBox.SelectedItem = TargetRole.HttpsService;
            HostBox.Text = "https://example.com/";
        }
        else if (kind == ProbeKind.Tcp)
        {
            RoleBox.SelectedItem = TargetRole.LocalDevice;
            HostBox.Text = "192.0.2.1";
        }
    }

    private void AddClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (KindBox.SelectedItem is not ProbeKind kind || RoleBox.SelectedItem is not TargetRole role)
                throw new ArgumentException("Choose a probe type and interpretation.");
            var host = HostBox.Text.Trim();
            var uri = kind == ProbeKind.Https ? new Uri(host, UriKind.Absolute) : null;
            int? port = kind == ProbeKind.Tcp
                ? int.TryParse(PortBox.Text, out var parsed) ? parsed : throw new ArgumentException("Enter a TCP port from 1 to 65535.")
                : null;
            var name = NameBox.Text.Trim();
            var target = new MonitorTarget(Guid.NewGuid().ToString("N"), name, kind,
                uri?.Host ?? host, role, port, uri).Validate();
            Target = target;
            DialogResult = true;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "Target is incomplete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
