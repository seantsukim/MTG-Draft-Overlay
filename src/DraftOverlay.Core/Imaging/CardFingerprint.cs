using System.Numerics;

namespace DraftOverlay.Core.Imaging;

/// <summary>
/// A size-independent description of a card image:
///  * <see cref="FullHash"/>: 64-bit DCT perceptual hash of the whole card.
///  * <see cref="ArtHash"/>: 64-bit DCT perceptual hash of the art box (the most distinctive part of an MTG card).
///  * <see cref="Layout"/>: a tiny standardized thumbnail used to score how much a rectangle looks like an MTG card frame.
///  * <see cref="Border"/>: mean brightness of the thin outer border ring. Magic cards have a black border, which
///    separates them from e.g. yellow- or white-bordered cards of other games that share a similar layout.
/// Every card region is resampled to a fixed size first, so a 60 px tall card and a 900 px tall card produce
/// comparable fingerprints.
/// </summary>
public sealed record CardFingerprint(ulong FullHash, ulong ArtHash, float[] Layout, byte Border)
{
    public const int HashSize = 32;
    public const int LayoutWidth = 12;
    public const int LayoutHeight = 16;
    public const int MaxDistance = 128;

    /// <summary>Art box position on a standard (M15-style) MTG frame, as fractions of the card.</summary>
    public static readonly (double X, double Y, double W, double H) ArtBox = (0.08, 0.11, 0.84, 0.45);

    /// <summary>Hamming distance over both hashes (0..128). Sum of two metrics, so still a metric (needed by the BK-tree).</summary>
    public int Distance(CardFingerprint other) =>
        BitOperations.PopCount(FullHash ^ other.FullHash) + BitOperations.PopCount(ArtHash ^ other.ArtHash);

    public static CardFingerprint Compute(GrayImage image, RectF cardRegion)
    {
        var full = image.Sample(cardRegion, HashSize, HashSize);
        var a = ArtBox;
        var art = image.Sample(cardRegion.Fraction(a.X, a.Y, a.W, a.H), HashSize, HashSize);
        var layout = image.Sample(cardRegion, LayoutWidth, LayoutHeight);
        return new CardFingerprint(PerceptualHash.Compute(full), PerceptualHash.Compute(art), Standardize(layout.Pixels),
            BorderBrightness(image, cardRegion));
    }

    public static CardFingerprint Compute(GrayImage wholeCard) =>
        Compute(wholeCard, new RectF(0, 0, wholeCard.Width, wholeCard.Height));

    /// <summary>
    /// Mean brightness of a thin ring just inside the card edge: about 1.5%-3% of the width on the sides and
    /// 1%-2.3% of the height top and bottom, which is inside the black border of a normal Magic card. The outermost
    /// pixel is skipped because the detected box can include a pixel of background.
    /// </summary>
    internal static byte BorderBrightness(GrayImage image, RectF cardRegion)
    {
        const int w = 128, h = 176;
        var s = image.Sample(cardRegion, w, h).Pixels;
        long sum = 0;
        int count = 0;
        for (int y = 2; y < h - 2; y++)
            for (int x = 2; x < w - 2; x++)
            {
                bool ring = x is 2 or 3 || x is w - 3 or w - 4 || y is 2 or 3 || y is h - 3 or h - 4;
                if (ring) { sum += s[y * w + x]; count++; }
            }
        return (byte)(sum / count);
    }

    /// <summary>Zero mean, unit variance, so correlation with the frame template ignores brightness/contrast.</summary>
    internal static float[] Standardize(byte[] pixels)
    {
        double mean = 0;
        foreach (var p in pixels) mean += p;
        mean /= pixels.Length;
        double var = 0;
        foreach (var p in pixels) var += (p - mean) * (p - mean);
        double sd = Math.Sqrt(var / pixels.Length);
        if (sd < 1e-6) sd = 1;
        var result = new float[pixels.Length];
        for (int i = 0; i < pixels.Length; i++) result[i] = (float)((pixels[i] - mean) / sd);
        return result;
    }
}

/// <summary>Classic DCT perceptual hash (pHash) of a 32x32 image: low 8x8 frequencies compared against their median.</summary>
public static class PerceptualHash
{
    private const int N = CardFingerprint.HashSize;
    private const int K = 8;
    private static readonly double[,] Cos = BuildCosTable();

    private static double[,] BuildCosTable()
    {
        var t = new double[K, N];
        for (int u = 0; u < K; u++)
            for (int x = 0; x < N; x++)
                t[u, x] = Math.Cos((2 * x + 1) * u * Math.PI / (2 * N));
        return t;
    }

    public static ulong Compute(GrayImage img)
    {
        if (img.Width != N || img.Height != N) throw new ArgumentException($"pHash expects a {N}x{N} image.");
        // Separable DCT, only the 8 lowest frequencies in each direction: O(32*32*8) per pass.
        var rows = new double[N, K];
        for (int y = 0; y < N; y++)
            for (int u = 0; u < K; u++)
            {
                double s = 0;
                for (int x = 0; x < N; x++) s += img.Pixels[y * N + x] * Cos[u, x];
                rows[y, u] = s;
            }
        Span<double> coeffs = stackalloc double[K * K];
        for (int v = 0; v < K; v++)
            for (int u = 0; u < K; u++)
            {
                double s = 0;
                for (int y = 0; y < N; y++) s += rows[y, u] * Cos[v, y];
                coeffs[v * K + u] = s;
            }
        // Median of the AC coefficients (skip DC, which only encodes brightness).
        Span<double> sorted = stackalloc double[K * K - 1];
        coeffs[1..].CopyTo(sorted);
        sorted.Sort();
        double median = (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
        ulong hash = 0;
        for (int i = 1; i < K * K; i++)
            if (coeffs[i] > median) hash |= 1UL << i;
        return hash;
    }
}
