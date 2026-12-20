using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Draws one badge per card: a rounded outline in the grade's colour and, at the bottom-left over the collector line
/// (clear of name, cost, art, rules text and power/toughness), a pill with the letter grade and the GIH win rate.
/// A "?" card gets four corner marks in its own shape instead of a full outline.
/// </summary>
internal sealed class LabelLayer : FrameworkElement
{
    private static readonly Typeface Bold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface Semi = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush Ink = Frozen(Color.FromRgb(0x12, 0x14, 0x18));
    private static readonly Brush Plate = Frozen(Color.FromArgb(0xE8, 0x14, 0x17, 0x1C));
    private static readonly Brush White = Frozen(Color.FromRgb(0xF4, 0xF6, 0xF8));

    private IReadOnlyList<OverlayItem> _items = [];

    /// <summary>Top-left of the monitor in screen pixels: items are in screen pixels.</summary>
    public Point Origin { get; set; }

    public IReadOnlyList<OverlayItem> Items => _items;

    public void Show(IReadOnlyList<OverlayItem> items)
    {
        _items = items;
        InvalidateVisual();
    }

    /// <summary>Badge text. Small cards get shorter text so it stays readable.</summary>
    internal static (string Grade, string? Rate) TextFor(OverlayItem item, double width)
    {
        if (item.Status != CardStatus.Rated || item.SubLabel is null) return (item.Label, null);
        string rate = item.SubLabel;
        return (item.Label, width switch
        {
            >= 140 => rate + (item.FromAllDecks ? " all" : ""),
            >= 90 => rate.Split('.')[0] + "%",
            _ => null,
        });
    }

    protected override void OnRender(DrawingContext context)
    {
        // Cards are measured in physical pixels; WPF draws in units that depend on the monitor's scaling.
        var dpi = VisualTreeHelper.GetDpi(this);
        context.PushTransform(new ScaleTransform(1 / dpi.DpiScaleX, 1 / dpi.DpiScaleY));
        double width = ActualWidth * dpi.DpiScaleX, height = ActualHeight * dpi.DpiScaleY;
        foreach (var item in _items) Draw(context, item, dpi.PixelsPerDip, width, height);
        context.Pop();
    }

    private void Draw(DrawingContext context, OverlayItem item, double pixelsPerDip, double screenWidth, double screenHeight)
    {
        var r = new Rect(item.ScreenRect.X - Origin.X, item.ScreenRect.Y - Origin.Y, item.ScreenRect.Width, item.ScreenRect.Height);
        var color = Color.FromRgb(item.Color.R, item.Color.G, item.Color.B);
        var brush = Frozen(color);
        bool unknown = item.Status == CardStatus.Unidentified;
        // Numbers from all decks look lighter: a thinner outline and a grade framed instead of filled.
        double line = Math.Clamp(r.Width * 0.014, 2, 5) * (item.FromAllDecks ? 0.6 : 1);
        var pen = new Pen(brush, line);
        pen.Freeze();
        double corner = 0.045 * r.Width;
        if (unknown) context.DrawGeometry(null, pen, CornerMarks(r, 0.22 * r.Width));
        else context.DrawRoundedRectangle(null, pen, r, corner, corner);

        var (grade, rate) = TextFor(item, r.Width);
        double h = Math.Clamp(0.088 * r.Height, 17, 44), size = h * 0.72, pad = h * 0.3;
        var gradeText = Text(grade, Bold, size, item.FromAllDecks ? brush : Ink);
        var rateText = rate is null ? null : Text(rate, Semi, size * 0.92, White);
        double gradeWidth = Math.Max(h * 1.2, gradeText.Width + 2 * pad), rateWidth = rateText is null ? 0 : rateText.Width + 2 * pad;
        // A card can hang off the edge of the screen; its badge should not.
        double x = Math.Clamp(r.X + 0.04 * r.Width, 0, Math.Max(0, screenWidth - gradeWidth - rateWidth));
        double y = Math.Clamp(r.Bottom - h - Math.Max(line, 0.025 * r.Height), 0, Math.Max(0, screenHeight - h));
        double radius = h / 2;

        if (rateText is not null)
        {
            context.DrawRoundedRectangle(Plate, null, new Rect(x, y, gradeWidth + rateWidth, h), radius, radius);
            context.DrawText(rateText, new Point(x + gradeWidth + pad * 0.8, y + (h - rateText.Height) / 2));
        }
        if (item.FromAllDecks)
        {
            double frame = Math.Max(1.5, h * 0.08);
            var framePen = new Pen(brush, frame);
            framePen.Freeze();
            context.DrawRoundedRectangle(Plate, framePen, new Rect(x + frame / 2, y + frame / 2, gradeWidth - frame, h - frame), radius, radius);
        }
        else context.DrawRoundedRectangle(brush, null, new Rect(x, y, gradeWidth, h), radius, radius);
        context.DrawText(gradeText, new Point(x + (gradeWidth - gradeText.Width) / 2, y + (h - gradeText.Height) / 2));

        FormattedText Text(string text, Typeface face, double emSize, Brush ink) =>
            new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, emSize, ink, pixelsPerDip);
    }

    private static StreamGeometry CornerMarks(Rect r, double length)
    {
        var marks = new StreamGeometry();
        using (var draw = marks.Open())
        {
            foreach (var (x, y, dx, dy) in new[] { (r.Left, r.Top, 1, 1), (r.Right, r.Top, -1, 1), (r.Left, r.Bottom, 1, -1), (r.Right, r.Bottom, -1, -1) })
            {
                draw.BeginFigure(new Point(x + dx * length, y), false, false);
                draw.LineTo(new Point(x, y), true, true);
                draw.LineTo(new Point(x, y + dy * length), true, true);
            }
        }
        marks.Freeze();
        return marks;
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
