using System.Windows;
using Nds.Core;

namespace Nds.Desktop;

public partial class AddDeviceDialog : Window
{
    private readonly DeviceProfile? _original;

    public AddDeviceDialog(IReadOnlyList<DeviceProfile> devices, DeviceProfile? original = null)
    {
        InitializeComponent();
        _original = original;
        Title = original is null ? "Add device · Network Diagnostics Studio" : "Edit device · Network Diagnostics Studio";
        ParentCombo.ItemsSource = devices.Where(device => !string.Equals(device.Id, original?.Id, StringComparison.OrdinalIgnoreCase))
            .OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        if (original is null) return;
        NameBox.Text = original.Name;
        KindBox.Text = original.Kind;
        IpBox.Text = original.IpAddress ?? string.Empty;
        MacBox.Text = original.MacAddress ?? string.Empty;
        SegmentBox.Text = original.TopologySegment ?? string.Empty;
        ManufacturerBox.Text = original.Manufacturer ?? string.Empty;
        ParentCombo.SelectedItem = ParentCombo.Items.Cast<DeviceProfile>().FirstOrDefault(device => device.Id == original.ParentId);
    }

    public DeviceProfile? Device { get; private set; }

    private void SaveClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(NameBox.Text) || string.IsNullOrWhiteSpace(KindBox.Text))
        {
            ErrorText.Text = "Enter a name and device type.";
            return;
        }
        Device = new DeviceProfile(_original?.Id ?? $"manual-{Guid.NewGuid():N}", NameBox.Text.Trim(), KindBox.Text.Trim(),
            (ParentCombo.SelectedItem as DeviceProfile)?.Id,
            string.IsNullOrWhiteSpace(SegmentBox.Text) ? null : SegmentBox.Text.Trim(), true,
            string.IsNullOrWhiteSpace(IpBox.Text) ? null : IpBox.Text.Trim(),
            string.IsNullOrWhiteSpace(MacBox.Text) ? null : MacBox.Text.Trim(),
            string.IsNullOrWhiteSpace(ManufacturerBox.Text) ? null : ManufacturerBox.Text.Trim(),
            _original?.ConnectionType, _original?.IsDiscovered ?? false);
        DialogResult = true;
    }
}
