using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Transparent window covering one monitor. Mouse and keyboard go straight to whatever is underneath, it never takes
/// focus, it is missing from Alt+Tab and the taskbar, Windows keeps it out of screen captures (so it never confuses
/// the card detector), and it is hidden altogether while there are no cards to label.
/// </summary>
internal sealed class OverlayWindow : Window
{
    private readonly LabelLayer _layer = new();
    private readonly Win32.Rect _area;
    private nint _handle;

    /// <summary>True when Windows keeps this window out of screen captures (Windows 10 version 2004 and later).</summary>
    public bool HiddenFromCapture { get; private set; }

    public nint Handle => _handle;

    public OverlayWindow(Win32.Rect area)
    {
        _area = area;
        Title = "MTG Draft Overlay labels";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Content = _layer;
        _layer.Origin = new Point(area.Left, area.Top);
    }

    internal LabelLayer Layer => _layer;

    /// <summary>Draws these cards; with none, the window hides so it costs nothing.</summary>
    public void Show(IReadOnlyList<OverlayItem> items)
    {
        _layer.Show(items);
        if (items.Count == 0)
        {
            if (IsVisible) Hide();
            return;
        }
        if (IsVisible) return;
        Show();
        Cover(); // also puts it back above windows that opened in the meantime
    }

    /// <summary>Creates the window handle without showing anything, so its styles can be checked.</summary>
    public void Prepare() => new WindowInteropHelper(this).EnsureHandle();

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        long style = Win32.GetWindowLongPtr(_handle, Win32.GwlExStyle);
        style |= Win32.WsExTransparent | Win32.WsExLayered | Win32.WsExNoActivate | Win32.WsExToolWindow;
        Win32.SetWindowLongPtr(_handle, Win32.GwlExStyle, (nint)style);
        HiddenFromCapture = Win32.SetWindowDisplayAffinity(_handle, Win32.WdaExcludeFromCapture);
        var source = HwndSource.FromHwnd(_handle)!;
        source.AddHook(PassThrough);
        // A transparent window drawn by the graphics card has to be copied back to memory on every change. These few
        // outlines and letters are cheaper to draw on the processor, and the graphics card is left to the game.
        source.CompositionTarget!.RenderMode = RenderMode.SoftwareOnly;
        Cover();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Cover();
        _layer.InvalidateVisual();
    }

    private void Cover() => Win32.SetWindowPos(_handle, Win32.HwndTopmost, _area.Left, _area.Top, _area.Width, _area.Height, Win32.SwpNoActivate);

    private static nint PassThrough(nint window, int message, nint w, nint l, ref bool handled)
    {
        if (message == Win32.WmNcHitTest) { handled = true; return Win32.HtTransparent; }
        if (message == Win32.WmMouseActivate) { handled = true; return Win32.MaNoActivate; }
        return 0;
    }
}
