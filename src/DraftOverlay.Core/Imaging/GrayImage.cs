namespace DraftOverlay.Core.Imaging;

/// <summary>An 8-bit grayscale image stored row-major. This is the only pixel format the detection pipeline uses.</summary>
public sealed class GrayImage
{
    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }

    public GrayImage(int width, int height)
        : this(width, height, new byte[checked(width * height)]) { }

    public GrayImage(int width, int height, byte[] pixels)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "Image must be non-empty.");
        if (pixels.Length < width * height) throw new ArgumentException("Pixel buffer too small.", nameof(pixels));
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    public byte this[int x, int y]
    {
        get => Pixels[y * Width + x];
        set => Pixels[y * Width + x] = value;
    }

    /// <summary>
    /// Converts a 32-bit BGRA buffer (GDI / Windows capture layout) to grayscale while box-downscaling by
    /// <paramref name="factor"/>. Runs in O(P) for P source pixels. If <paramref name="reuse"/> has the right size it is
    /// overwritten instead of allocating, so steady-state capture allocates nothing.
    /// </summary>
    public static unsafe GrayImage FromBgra(byte* bgra, int width, int height, int stride, int factor, GrayImage? reuse = null)
    {
        if (factor < 1) throw new ArgumentOutOfRangeException(nameof(factor));
        int ow = width / factor, oh = height / factor;
        var img = reuse is not null && reuse.Width == ow && reuse.Height == oh ? reuse : new GrayImage(ow, oh);
        int area = factor * factor;
        var dst = img.Pixels;
        for (int oy = 0; oy < oh; oy++)
        {
            for (int ox = 0; ox < ow; ox++)
            {
                int sum = 0;
                for (int dy = 0; dy < factor; dy++)
                {
                    byte* row = bgra + (long)(oy * factor + dy) * stride + ox * factor * 4;
                    for (int dx = 0; dx < factor; dx++, row += 4)
                        sum += (row[2] * 77 + row[1] * 150 + row[0] * 29) >> 8; // Rec.601 luma
                }
                dst[oy * ow + ox] = (byte)(sum / area);
            }
        }
        return img;
    }

    public static GrayImage FromBgra(byte[] bgra, int width, int height, int stride, int factor, GrayImage? reuse = null)
    {
        unsafe
        {
            fixed (byte* p = bgra) return FromBgra(p, width, height, stride, factor, reuse);
        }
    }

    /// <summary>
    /// Resamples the region <paramref name="region"/> (in this image's coordinates) into a new
    /// <paramref name="outWidth"/> x <paramref name="outHeight"/> image. Uses box-averaged bilinear samples so that
    /// shrinking a large card does not alias. This is what makes identification independent of on-screen card size.
    /// </summary>
    public GrayImage Sample(RectF region, int outWidth, int outHeight)
    {
        var result = new GrayImage(outWidth, outHeight);
        double stepX = region.Width / outWidth, stepY = region.Height / outHeight;
        int kx = Math.Clamp((int)Math.Ceiling(stepX), 1, 4), ky = Math.Clamp((int)Math.Ceiling(stepY), 1, 4);
        for (int y = 0; y < outHeight; y++)
        {
            for (int x = 0; x < outWidth; x++)
            {
                double sum = 0;
                for (int j = 0; j < ky; j++)
                {
                    double sy = region.Y + (y + (j + 0.5) / ky) * stepY - 0.5;
                    for (int i = 0; i < kx; i++)
                    {
                        double sx = region.X + (x + (i + 0.5) / kx) * stepX - 0.5;
                        sum += Bilinear(sx, sy);
                    }
                }
                result.Pixels[y * outWidth + x] = (byte)Math.Clamp((int)(sum / (kx * ky) + 0.5), 0, 255);
            }
        }
        return result;
    }

    private double Bilinear(double x, double y)
    {
        x = Math.Clamp(x, 0, Width - 1);
        y = Math.Clamp(y, 0, Height - 1);
        int x0 = (int)x, y0 = (int)y;
        int x1 = Math.Min(x0 + 1, Width - 1), y1 = Math.Min(y0 + 1, Height - 1);
        double fx = x - x0, fy = y - y0;
        double top = Pixels[y0 * Width + x0] * (1 - fx) + Pixels[y0 * Width + x1] * fx;
        double bottom = Pixels[y1 * Width + x0] * (1 - fx) + Pixels[y1 * Width + x1] * fx;
        return top * (1 - fy) + bottom * fy;
    }

    public GrayImage Clone() => new(Width, Height, (byte[])Pixels.Clone());
}

/// <summary>Floating point rectangle. Used for card bounds in both frame and screen coordinates.</summary>
public readonly record struct RectF(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double Area => Width * Height;
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;

    public RectF Scale(double s, double offsetX = 0, double offsetY = 0) =>
        new(X * s + offsetX, Y * s + offsetY, Width * s, Height * s);

    /// <summary>Sub-rectangle given as fractions of this rectangle (0..1).</summary>
    public RectF Fraction(double fx, double fy, double fw, double fh) =>
        new(X + Width * fx, Y + Height * fy, Width * fw, Height * fh);

    public double IntersectionArea(RectF o)
    {
        double w = Math.Min(Right, o.Right) - Math.Max(X, o.X);
        double h = Math.Min(Bottom, o.Bottom) - Math.Max(Y, o.Y);
        return w > 0 && h > 0 ? w * h : 0;
    }

    public double IoU(RectF o)
    {
        double inter = IntersectionArea(o);
        return inter <= 0 ? 0 : inter / (Area + o.Area - inter);
    }
}
