using DraftOverlay.Core.Imaging;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Copies one monitor into a reused bitmap with GDI and turns it into a brightness + colour frame. Screens up to
/// 1440 rows are analysed at full size (small cards stay recognisable); larger ones are averaged down. After the first
/// frame nothing is allocated.
/// </summary>
internal sealed class ScreenCapture : IFrameSource
{
    private readonly Win32.Rect _area;
    private readonly int _factor;
    private readonly nint _screen, _memory, _bitmap, _oldBitmap, _pixels;
    private (GrayImage, Chroma)? _reuse;
    private bool _disposed;

    public ScreenCapture(Win32.Rect area)
    {
        _area = area;
        _factor = Math.Max(1, area.Height / 1080);
        _screen = Win32.GetDC(0);
        _memory = Win32.CreateCompatibleDC(_screen);
        _bitmap = Win32.CreateBitmap(_screen, area.Width, area.Height, out _pixels);
        if (_bitmap == 0)
        {
            Win32.DeleteDC(_memory);
            Win32.ReleaseDC(0, _screen);
            throw new InvalidOperationException("Windows did not allow the screen to be read.");
        }
        _oldBitmap = Win32.SelectObject(_memory, _bitmap);
    }

    public int Factor => _factor;

    /// <summary>The current picture, or null while the screen cannot be read (locked PC, permission prompt).</summary>
    public Frame? Capture()
    {
        if (_disposed || !Win32.CopyScreen(_memory, _screen, _area)) return null;
        Win32.GdiFlush();
        unsafe
        {
            _reuse = GrayImage.FromBgraWithChroma((byte*)_pixels, _area.Width, _area.Height, _area.Width * 4, _factor, _reuse);
        }
        var (luma, chroma) = _reuse.Value;
        return new Frame(luma, _factor, _area.Left, _area.Top, chroma);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Win32.SelectObject(_memory, _oldBitmap);
        Win32.DeleteObject(_bitmap);
        Win32.DeleteDC(_memory);
        Win32.ReleaseDC(0, _screen);
    }
}
