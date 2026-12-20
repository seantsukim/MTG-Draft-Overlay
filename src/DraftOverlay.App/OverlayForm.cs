using System.Drawing.Drawing2D;
using System.Drawing.Text;
using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Borderless, top-most, fully click-through window covering one monitor. It draws a grade badge and coloured
/// outline on every detected card and nothing anywhere else.
///   * WS_EX_LAYERED + colour key: everything except the badges is fully transparent.
///   * WS_EX_TRANSPARENT + WM_NCHITTEST=HTTRANSPARENT: every mouse click and scroll goes to the app underneath.
///   * WS_EX_NOACTIVATE + ShowWithoutActivation: it never takes keyboard focus.
///   * WDA_EXCLUDEFROMCAPTURE: our own screen capture does not see the badges, so they never confuse detection.
/// </summary>
internal sealed class OverlayForm : Form
{
    // A near-black key colour: anything painted exactly this colour is see-through.
    private static readonly Color Key = Color.FromArgb(1, 0, 1);
    private IReadOnlyList<OverlayItem> _items = [];

    public bool ExcludedFromCapture { get; private set; }

    public OverlayForm(Rectangle monitorBounds)
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Bounds = monitorBounds;
        BackColor = Key;
        TransparencyKey = Key;
        DoubleBuffered = true;
        Text = "MTG Draft Overlay (display)";
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW |
                          NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ExcludedFromCapture = NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_NCHITTEST)
        {
            m.Result = NativeMethods.HTTRANSPARENT;
            return;
        }
        base.WndProc(ref m);
    }

    /// <summary>Thread-safe: called from the capture thread. Only the changed areas are repainted.</summary>
    public void SetItems(IReadOnlyList<OverlayItem> items)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                var old = _items;
                _items = items;
                foreach (var i in old) Invalidate(Inflate(ToClient(i.ScreenRect)));
                foreach (var i in items) Invalidate(Inflate(ToClient(i.ScreenRect)));
            });
        }
        catch (InvalidOperationException) { /* window closing */ }
    }

    private static Rectangle Inflate(Rectangle r) { r.Inflate(8, 8); return r; }

    private Rectangle ToClient(Core.Imaging.RectF r) =>
        new((int)Math.Round(r.X - Bounds.X), (int)Math.Round(r.Y - Bounds.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        // No anti-aliasing: blended edge pixels against the colour key would show as a dark fringe.
        g.SmoothingMode = SmoothingMode.None;
        g.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
        foreach (var item in _items) DrawItem(g, item);
    }

    private void DrawItem(Graphics g, OverlayItem item)
    {
        var card = ToClient(item.ScreenRect);
        var color = Color.FromArgb(item.Color.R, item.Color.G, item.Color.B);
        float stroke = Math.Clamp(card.Width / 70f, 2f, 5f);

        using (var pen = new Pen(color, stroke))
        {
            if (item.Status == CardStatus.Unidentified) pen.DashStyle = DashStyle.Dash;
            g.DrawRectangle(pen, card.X, card.Y, card.Width - 1, card.Height - 1);
        }

        // Badge sits at the bottom of the art box so the card's name and rules text stay readable.
        float big = Math.Clamp(card.Width * 0.12f, 8f, 30f);
        float small = Math.Max(7f, big * 0.62f);
        bool compact = card.Width < 90; // tiny cards: grade only
        using var bigFont = new Font("Segoe UI", big, FontStyle.Bold, GraphicsUnit.Pixel);
        using var smallFont = new Font("Segoe UI", small, FontStyle.Bold, GraphicsUnit.Pixel);
        var labelSize = g.MeasureString(item.Label, bigFont);
        var subSize = compact || item.SubLabel is null ? SizeF.Empty : g.MeasureString(item.SubLabel, smallFont);
        float pad = big * 0.25f;
        float w = labelSize.Width + (subSize.Width > 0 ? subSize.Width + pad : 0) + pad * 2;
        float h = Math.Max(labelSize.Height, subSize.Height) + pad;
        w = Math.Min(w, card.Width - 4);
        var badge = new RectangleF(card.X + (card.Width - w) / 2, card.Y + card.Height * 0.44f, w, h);

        using (var fill = new SolidBrush(Color.FromArgb(24, 24, 28)))
            g.FillRectangle(fill, badge);
        using (var pen = new Pen(color, Math.Max(1.5f, stroke * 0.7f)))
            g.DrawRectangle(pen, badge.X, badge.Y, badge.Width, badge.Height);
        using (var brush = new SolidBrush(color))
            g.DrawString(item.Label, bigFont, brush, badge.X + pad, badge.Y + (h - labelSize.Height) / 2);
        if (subSize.Width > 0)
            g.DrawString(item.SubLabel, smallFont, Brushes.White,
                badge.X + pad + labelSize.Width + pad * 0.5f, badge.Y + (h - subSize.Height) / 2);
    }
}
