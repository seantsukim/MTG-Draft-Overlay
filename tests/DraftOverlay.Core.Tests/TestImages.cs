using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Tests;

/// <summary>
/// Procedurally drawn "screenshots" so detection can be tested deterministically without copyrighted card images.
/// MTG cards are drawn with a standard frame: black border, title bar, art box, type line, text box. Each seed gives
/// different art and rules text, i.e. a different card.
/// </summary>
internal static class TestImages
{
    public const double CardAspect = 63.0 / 88.0;

    public static GrayImage Background(int w, int h, int seed = 0, bool noisy = true)
    {
        var img = new GrayImage(w, h);
        var rng = new Random(seed);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                // Smooth gradient plus mild noise: textured like a game table, but no hard edges.
                int v = 85 + (int)(25 * Math.Sin(x / 90.0) * Math.Cos(y / 70.0)) + (noisy ? rng.Next(-6, 7) : 0);
                img[x, y] = (byte)Math.Clamp(v, 0, 255);
            }
        return img;
    }

    public static RectF CardRect(double x, double y, double height) => new(x, y, height * CardAspect, height);

    public static void DrawMtgCard(GrayImage img, RectF r, int seed) => Draw(img, r, (u, v) => MtgPixel(u, v, seed));

    /// <summary>A standard playing card: white face, thin grey edge, suit pips.</summary>
    public static void DrawPlayingCard(GrayImage img, RectF r, int seed) => Draw(img, r, (u, v) =>
    {
        if (u < 0.02 || u > 0.98 || v < 0.015 || v > 0.985) return 150;
        double[] pips = seed % 2 == 0 ? [0.3, 0.5, 0.7] : [0.25, 0.42, 0.58, 0.75];
        foreach (var py in pips)
            if (Math.Pow((u - 0.5) / 0.08, 2) + Math.Pow((v - py) / 0.05, 2) < 1) return 30;
        if (u < 0.15 && v < 0.12) return 40; // corner index
        return 245;
    });

    /// <summary>
    /// A card from a different game with a layout deliberately similar to Magic (art window on top, text below), but a
    /// bright yellow border, which in grayscale is light rather than black.
    /// </summary>
    public static void DrawOtherGameCard(GrayImage img, RectF r, int seed) => Draw(img, r, (u, v) =>
    {
        if (u < 0.045 || u > 0.955 || v < 0.035 || v > 0.965) return 205; // yellow border
        return MtgPixel(0.04 + u * 0.92, 0.03 + v * 0.94, seed + 10_000) / 2 + 100;
    });

    /// <summary>The reference image Scryfall would serve for this synthetic card (488x680, like "normal" images).</summary>
    public static GrayImage ReferenceImage(int seed)
    {
        var img = new GrayImage(488, 680);
        DrawMtgCard(img, new RectF(0, 0, 488, 680), seed);
        return img;
    }

    public static string NameFor(int seed) => $"Test Card {seed}";

    /// <summary>Reference index of <paramref name="count"/> synthetic cards.</summary>
    public static CardIndex BuildIndex(int count, int firstSeed = 1) =>
        new("TST", Enumerable.Range(firstSeed, count).Select(s => new ReferenceCard(NameFor(s), CardFingerprint.Compute(ReferenceImage(s)))));

    /// <summary>
    /// 17Lands-style game counts for the same cards: every card played in white-blue and black-red decks, with GIH win
    /// rates spread between 48% and 60% (and different in the two colour pairs, so filtering by colours matters).
    /// </summary>
    public static GameTotals BuildTotals(int count, int firstSeed = 1)
    {
        var names = Enumerable.Range(firstSeed, count).Select(NameFor).ToList();
        var totals = new GameTotals(names);
        for (int i = 0; i < count; i++)
        {
            int s = firstSeed + i;
            double wr = 0.48 + 0.12 * ((s * 37) % 100) / 100.0;
            totals.AddInHand(DeckColors.White | DeckColors.Blue, i, 3000, (long)(3000 * wr));
            totals.AddInHand(DeckColors.Black | DeckColors.Red, i, 2000, (long)(2000 * (1.08 - wr)));
        }
        totals.AddGames(DeckColors.White | DeckColors.Blue, 50_000, 28_000);
        totals.AddGames(DeckColors.Black | DeckColors.Red, 40_000, 21_000);
        return totals;
    }

    public static RatingsView BuildRatings(int count, int firstSeed = 1, DeckColors colors = DeckColors.None) =>
        RatingsView.Build(BuildTotals(count, firstSeed), colors);

    public static OverlayPipeline Pipeline(CardIndex index, RatingsView ratings) => new() { Index = index, Ratings = ratings };

    private static void Draw(GrayImage img, RectF r, Func<double, double, int> shade)
    {
        int x0 = (int)Math.Round(r.X), y0 = (int)Math.Round(r.Y);
        int x1 = (int)Math.Round(r.Right), y1 = (int)Math.Round(r.Bottom);
        for (int y = Math.Max(0, y0); y < Math.Min(img.Height, y1); y++)
            for (int x = Math.Max(0, x0); x < Math.Min(img.Width, x1); x++)
            {
                double u = (x + 0.5 - r.X) / r.Width, v = (y + 0.5 - r.Y) / r.Height;
                // Rounded corners like real cards.
                double cu = Math.Min(u, 1 - u) * r.Width, cv = Math.Min(v, 1 - v) * r.Height;
                double rad = r.Width * 0.045;
                if (cu < rad && cv < rad && Math.Pow(rad - cu, 2) + Math.Pow(rad - cv, 2) > rad * rad) continue;
                img[x, y] = (byte)Math.Clamp(shade(u, v), 0, 255);
            }
    }

    private static int MtgPixel(double u, double v, int seed)
    {
        if (u < 0.035 || u > 0.965 || v < 0.025 || v > 0.975) return 12;              // black border
        int frame = 120 + seed * 23 % 60;                                              // frame colour varies by card colour
        if (v > 0.045 && v < 0.10 && u > 0.06 && u < 0.94)                             // title bar
            return u > 0.09 && u < 0.09 + 0.35 + seed % 5 * 0.06 && v > 0.06 && v < 0.085 ? 40 : 225;
        if (v > 0.11 && v < 0.56 && u > 0.08 && u < 0.92)                              // art box
            return Art((u - 0.08) / 0.84, (v - 0.11) / 0.45, seed);
        if (v > 0.565 && v < 0.625 && u > 0.06 && u < 0.94)                            // type line
            return u > 0.09 && u < 0.3 + seed % 7 * 0.05 && v > 0.58 && v < 0.61 ? 40 : 220;
        if (v > 0.635 && v < 0.91 && u > 0.08 && u < 0.92)                             // rules text box
        {
            double line = (v - 0.65) / 0.035;
            int li = (int)line;
            double len = 0.35 + ((seed * 13 + li * 7) % 10) * 0.05;
            bool text = line >= 0 && li < 6 + seed % 2 && line - li < 0.45 && u > 0.11 && u < 0.11 + len * 0.78;
            return text ? 50 : 235;
        }
        return frame;
    }

    /// <summary>Deterministic, seed-specific "art": a few gradients and blobs, different for every seed.</summary>
    private static int Art(double u, double v, int seed)
    {
        var rng = new Random(seed * 7919);
        double val = 110 + 50 * Math.Sin(u * (2 + rng.NextDouble() * 5) + v * (1 + rng.NextDouble() * 4) + rng.NextDouble() * 6);
        for (int i = 0; i < 5; i++)
        {
            double cx = rng.NextDouble(), cy = rng.NextDouble(), rr = 0.08 + rng.NextDouble() * 0.25;
            double amp = rng.NextDouble() * 160 - 80;
            double d2 = ((u - cx) * (u - cx) + (v - cy) * (v - cy)) / (rr * rr);
            if (d2 < 1) val += amp * (1 - d2);
        }
        return (int)val;
    }
}
