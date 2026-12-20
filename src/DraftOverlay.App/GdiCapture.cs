using System.ComponentModel;
using System.Drawing.Imaging;
using DraftOverlay.Core.Imaging;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// Captures one monitor with GDI BitBlt into a reused bitmap and converts it to a downscaled grayscale frame.
/// Steady state allocates nothing; a 1080p capture plus conversion takes a few milliseconds.
/// </summary>
internal sealed class GdiScreenCapture : IFrameSource
{
    private readonly Rectangle _bounds;
    private readonly int _factor;
    private readonly Bitmap _bitmap;
    private readonly Graphics _graphics;
    private GrayImage? _reuse;

    public GdiScreenCapture(Rectangle monitorBounds)
    {
        _bounds = monitorBounds;
        // Analyse at roughly 1080p or less: plenty for identification and keeps CPU low on 1440p/4K screens.
        _factor = Math.Max(1, (int)Math.Round(monitorBounds.Height / 540.0));
        _bitmap = new Bitmap(monitorBounds.Width, monitorBounds.Height, PixelFormat.Format32bppArgb);
        _graphics = Graphics.FromImage(_bitmap);
    }

    public Frame? Capture()
    {
        try
        {
            _graphics.CopyFromScreen(_bounds.Location, Point.Empty, _bounds.Size, CopyPixelOperation.SourceCopy);
        }
        catch (Win32Exception)
        {
            return null; // secure desktop / lock screen / UAC prompt: nothing to analyse, show nothing
        }
        var data = _bitmap.LockBits(new Rectangle(Point.Empty, _bitmap.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe
            {
                _reuse = GrayImage.FromBgra((byte*)data.Scan0, data.Width, data.Height, data.Stride, _factor, _reuse);
            }
        }
        finally
        {
            _bitmap.UnlockBits(data);
        }
        return new Frame(_reuse, _factor, _bounds.X, _bounds.Y);
    }

    public void Dispose()
    {
        _graphics.Dispose();
        _bitmap.Dispose();
    }
}

internal static class GdiImageDecoder
{
    /// <summary>Decodes a Scryfall JPEG/PNG to grayscale for fingerprinting.</summary>
    public static GrayImage Decode(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var bmp = new Bitmap(ms);
        var data = bmp.LockBits(new Rectangle(Point.Empty, bmp.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            unsafe { return GrayImage.FromBgra((byte*)data.Scan0, data.Width, data.Height, data.Stride, 1); }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}
