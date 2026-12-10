using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Nds.Core;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace Nds.Desktop;

public sealed class LatencyChart : FrameworkElement
{
    public static readonly DependencyProperty SamplesProperty = DependencyProperty.Register(
        nameof(Samples), typeof(IReadOnlyList<ProbeSample>), typeof(LatencyChart),
        new FrameworkPropertyMetadata(Array.Empty<ProbeSample>(), FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<ProbeSample> Samples
    {
        get => (IReadOnlyList<ProbeSample>)GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 30 || height < 30) return;
        var surface = BrushFor("SurfaceBrush", Color.FromRgb(17, 30, 51));
        var grid = BrushFor("GridBrush", Color.FromRgb(47, 65, 91));
        var accent = BrushFor("AccentBrush", Color.FromRgb(81, 198, 255));
        var muted = BrushFor("MutedBrush", Color.FromRgb(151, 169, 193));
        drawingContext.DrawRoundedRectangle(surface, null, new Rect(0, 0, width, height), 10, 10);
        var plot = new Rect(44, 12, Math.Max(1, width - 56), Math.Max(1, height - 38));
        for (var row = 0; row <= 3; row++)
        {
            var y = plot.Top + plot.Height * row / 3d;
            drawingContext.DrawLine(new Pen(grid, 1), new Point(plot.Left, y), new Point(plot.Right, y));
        }

        var samples = Samples.Where(s => s.Succeeded && s.LatencyMs is not null).TakeLast(60).ToArray();
        if (samples.Length == 0)
        {
            DrawText(drawingContext, "Waiting for successful probe samples", muted, 12, new Point(plot.Left + 6, plot.Top + plot.Height / 2));
            return;
        }

        var maximum = Math.Max(5, samples.Max(s => s.LatencyMs!.Value) * 1.2);
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var x = samples.Length == 1 ? plot.Left + plot.Width : plot.Left + plot.Width * i / (samples.Length - 1d);
                var y = plot.Bottom - Math.Clamp(samples[i].LatencyMs!.Value / maximum, 0, 1) * plot.Height;
                if (i == 0) context.BeginFigure(new Point(x, y), false, false);
                else context.LineTo(new Point(x, y), true, false);
            }
        }
        geometry.Freeze();
        drawingContext.DrawGeometry(null, new Pen(accent, 2.5), geometry);
        var last = samples[^1];
        DrawText(drawingContext, $"{last.LatencyMs:0.0} ms", accent, 11, new Point(plot.Right - 56, 4));
        DrawText(drawingContext, samples[0].TimestampUtc.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture), muted, 10,
            new Point(plot.Left, plot.Bottom + 7));
        DrawText(drawingContext, last.TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture), muted, 10,
            new Point(Math.Max(plot.Left, plot.Right - 60), plot.Bottom + 7));
    }

    private void DrawText(DrawingContext context, string text, Brush brush, double fontSize, Point point)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), fontSize, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(formatted, point);
    }

    private Brush BrushFor(string name, Color fallback) => TryFindResource(name) as Brush ?? new SolidColorBrush(fallback);
}
