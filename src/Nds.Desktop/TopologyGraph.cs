using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Nds.Core;
using WpfPoint = System.Windows.Point;
using WpfSize = System.Windows.Size;
using MediaBrush = System.Windows.Media.Brush;
using MediaBrushes = System.Windows.Media.Brushes;
using MediaPen = System.Windows.Media.Pen;
using MediaFontFamily = System.Windows.Media.FontFamily;

namespace Nds.Desktop;

public sealed class TopologyGraph : FrameworkElement
{
    public static readonly DependencyProperty DevicesProperty = DependencyProperty.Register(
        nameof(Devices), typeof(IReadOnlyList<DeviceProfile>), typeof(TopologyGraph),
        new FrameworkPropertyMetadata(Array.Empty<DeviceProfile>(), FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<DeviceProfile> Devices
    {
        get => (IReadOnlyList<DeviceProfile>)GetValue(DevicesProperty);
        set => SetValue(DevicesProperty, value);
    }

    protected override WpfSize MeasureOverride(WpfSize availableSize)
    {
        var depth = GetDepths(Devices);
        var maxDepth = depth.Count == 0 ? 0 : depth.Values.Max();
        return new WpfSize(double.IsInfinity(availableSize.Width) ? 820 : availableSize.Width,
            Math.Max(160, 72 + (maxDepth + 1) * 132));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var devices = Devices;
        if (devices.Count == 0)
        {
            DrawText(drawingContext, "No devices yet. Refresh local inventory or add a device manually.",
                13, FindBrush("MutedBrush", MediaBrushes.Gray), new WpfPoint(20, 28));
            return;
        }

        var width = ActualWidth > 0 ? ActualWidth : 820;
        var byId = devices.ToDictionary(device => device.Id, StringComparer.OrdinalIgnoreCase);
        var depths = GetDepths(devices);
        var rows = devices.GroupBy(device => depths[device.Id]).OrderBy(group => group.Key)
            .ToDictionary(group => group.Key, group => group.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ToArray());
        var positions = new Dictionary<string, WpfPoint>(StringComparer.OrdinalIgnoreCase);
        foreach (var (depth, row) in rows)
        {
            var y = 55 + depth * 132;
            var cardWidth = Math.Min(224, Math.Max(146, width / (row.Length + 1) * .84));
            for (var index = 0; index < row.Length; index++)
                positions[row[index].Id] = new WpfPoint(width * (index + 1) / (row.Length + 1), y + 42);
        }

        var edgePen = new MediaPen(FindBrush("BorderBrush", MediaBrushes.Gray), 1.5);
        foreach (var device in devices)
        {
            if (device.ParentId is not { Length: > 0 } parent || !byId.ContainsKey(parent)
                || !positions.TryGetValue(parent, out var from) || !positions.TryGetValue(device.Id, out var to)) continue;
            var mid = (from.Y + to.Y) / 2;
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new WpfPoint(from.X, from.Y + 31), false, false);
                context.PolyLineTo([new WpfPoint(from.X, mid), new WpfPoint(to.X, mid), new WpfPoint(to.X, to.Y - 31)], true, false);
            }
            geometry.Freeze();
            drawingContext.DrawGeometry(null, edgePen, geometry);
        }

        var cardBrush = FindBrush("SurfaceBrush", MediaBrushes.White);
        var titleBrush = FindBrush("TextBrush", MediaBrushes.Black);
        var secondaryBrush = FindBrush("MutedBrush", MediaBrushes.Gray);
        var accentBrush = FindBrush("AccentBrush", MediaBrushes.SteelBlue);
        foreach (var device in devices)
        {
            var center = positions[device.Id];
            var cardWidth = Math.Min(224, Math.Max(146, width / (rows[depths[device.Id]].Length + 1) * .84));
            var rect = new Rect(center.X - cardWidth / 2, center.Y - 32, cardWidth, 64);
            var outline = device.IsManuallyAdded ? FindBrush("SuccessBrush", accentBrush) : accentBrush;
            drawingContext.DrawRoundedRectangle(cardBrush, new MediaPen(outline, 1.3), rect, 10, 10);
            DrawText(drawingContext, device.Name, 12, titleBrush, new WpfPoint(rect.X + 11, rect.Y + 8), cardWidth - 22, FontWeights.SemiBold);
            var details = string.Join(" · ", new[] { device.Kind, device.IpAddress, device.MacAddress }.Where(value => !string.IsNullOrWhiteSpace(value)));
            DrawText(drawingContext, details, 9.5, secondaryBrush, new WpfPoint(rect.X + 11, rect.Y + 30), cardWidth - 22);
            var origin = device.SourceLabel.ToUpperInvariant();
            DrawText(drawingContext, origin, 8, outline, new WpfPoint(rect.X + 11, rect.Y + 48), cardWidth - 22, FontWeights.Bold);
        }
    }

    private static Dictionary<string, int> GetDepths(IReadOnlyList<DeviceProfile> devices)
    {
        var byId = devices.ToDictionary(device => device.Id, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var device in devices)
        {
            var depth = 0;
            var current = device;
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { device.Id };
            while (current.ParentId is { Length: > 0 } parent && byId.TryGetValue(parent, out var ancestor) && visited.Add(parent))
            {
                depth++;
                current = ancestor;
            }
            result[device.Id] = depth;
        }
        return result;
    }

    private MediaBrush FindBrush(string key, MediaBrush fallback) => TryFindResource(key) as MediaBrush ?? fallback;

    private void DrawText(DrawingContext context, string text, double size, MediaBrush brush, WpfPoint origin,
        double maxWidth = double.PositiveInfinity, FontWeight? weight = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, System.Windows.FlowDirection.LeftToRight,
            new Typeface(new MediaFontFamily("Segoe UI"), FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = maxWidth,
            Trimming = TextTrimming.CharacterEllipsis
        };
        context.DrawText(formatted, origin);
    }
}
