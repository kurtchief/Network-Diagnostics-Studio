using System.Windows;

namespace Nds.Desktop;

public partial class TrustAgentDialog : Window
{
    public TrustAgentDialog()
    {
        InitializeComponent();
        ConnectionTypeBox.SelectedIndex = 0;
    }

    public string AgentId => IdBox.Text.Trim();
    public string AgentName => NameBox.Text.Trim();
    public string CertificateThumbprint => ThumbprintBox.Text.Trim();
    public string ConnectionType => (ConnectionTypeBox.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString() ?? "unknown";
    public string AccessPointId => AccessPointBox.Text.Trim();
    public string TopologySegment => TopologySegmentBox.Text.Trim();

    private void TrustClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AgentId) || string.IsNullOrWhiteSpace(AgentName)
            || string.IsNullOrWhiteSpace(CertificateThumbprint))
        {
            ErrorText.Text = "Enter an agent ID, display name, and certificate thumbprint.";
            return;
        }
        DialogResult = true;
    }
}
