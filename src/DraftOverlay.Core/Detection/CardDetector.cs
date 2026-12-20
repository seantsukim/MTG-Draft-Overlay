using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Detection;

public sealed class DetectorOptions
{
    /// <summary>MTG cards are 63 x 88 mm, an aspect ratio (w/h) of about 0.716.</summary>
    public double CardAspect { get; set; } = 63.0 / 88.0;
    public double AspectTolerance { get; set; } = 0.09;
    /// <summary>Smallest card height (in detection-frame pixels) worth analysing. Below this the art is unreadable.</summary>
    public int MinCardHeight { get; set; } = 36;
    /// <summary>Sobel |Gx|+|Gy| threshold for a pixel to count as an edge.</summary>
    public int EdgeThreshold { get; set; } = 90;
    /// <summary>Fraction of the rectangle's perimeter that must lie on edges for it to count as a card outline.</summary>
    public double MinPerimeterCoverage { get; set; } = 0.35;
    /// <summary>Upper bound on candidates per frame so a pathological screen cannot blow up the work.</summary>
    public int MaxCandidates { get; set; } = 64;
}

/// <summary>
/// Finds card-shaped rectangles in a grayscale frame.
///   1. Sobel edge map, O(P) for P pixels.
///   2. 8-connected components of edge pixels (iterative flood fill), O(P). A card's outline is one closed loop, so
///      its component's bounding box is the card, whatever its size on screen.
///   3. Keep boxes with a card aspect ratio whose perimeter really is an edge (rejects blobs of text, icons, etc.).
///   4. Suppress boxes nested inside a bigger accepted card, sorted by area: O(N log N) for N candidates.
/// This step only says "card-shaped"; <see cref="CardIdentifier"/> decides whether it is an MTG card.
/// </summary>
public sealed class CardDetector
{
    private readonly DetectorOptions _o;
    // Reused buffers: memory is O(P) and steady-state detection allocates almost nothing.
    private byte[] _edges = [];
    private int[] _stack = [];

    public CardDetector(DetectorOptions? options = null) => _o = options ?? new DetectorOptions();

    public IReadOnlyList<RectF> Detect(GrayImage img)
    {
        int w = img.Width, h = img.Height;
        if (w < 3 || h < 3) return [];
        BuildEdgeMap(img);

        var candidates = new List<RectF>();
        var px = img.Pixels;
        for (int start = 0; start < w * h; start++)
        {
            if (_edges[start] != 1) continue;
            var (minX, minY, maxX, maxY) = FloodFill(start, w, h);
            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            if (bh < _o.MinCardHeight) continue;
            double aspect = (double)bw / bh;
            if (Math.Abs(aspect - _o.CardAspect) > _o.AspectTolerance) continue;
            var rect = new RectF(minX, minY, bw, bh);
            if (PerimeterCoverage(rect, w) < _o.MinPerimeterCoverage) continue;
            candidates.Add(rect);
        }
        return SuppressNested(candidates);
    }

    private void BuildEdgeMap(GrayImage img)
    {
        int w = img.Width, h = img.Height, n = w * h;
        if (_edges.Length < n) { _edges = new byte[n]; _stack = new int[n]; }
        Array.Clear(_edges, 0, n);
        var p = img.Pixels;
        int t = _o.EdgeThreshold;
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int i = row + x;
                int tl = p[i - w - 1], tc = p[i - w], tr = p[i - w + 1];
                int ml = p[i - 1], mr = p[i + 1];
                int bl = p[i + w - 1], bc = p[i + w], br = p[i + w + 1];
                int gx = (tr + 2 * mr + br) - (tl + 2 * ml + bl);
                int gy = (bl + 2 * bc + br) - (tl + 2 * tc + tr);
                if (Math.Abs(gx) + Math.Abs(gy) >= t) _edges[i] = 1;
            }
        }
    }

    /// <summary>Marks the component as visited (2) and returns its bounding box.</summary>
    private (int, int, int, int) FloodFill(int start, int w, int h)
    {
        int top = 0;
        _stack[top++] = start;
        _edges[start] = 2;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        while (top > 0)
        {
            int i = _stack[--top];
            int x = i % w, y = i / w;
            if (x < minX) minX = x;
            if (x > maxX) maxX = x;
            if (y < minY) minY = y;
            if (y > maxY) maxY = y;
            for (int dy = -1; dy <= 1; dy++)
            {
                int ny = y + dy;
                if ((uint)ny >= (uint)h) continue;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = x + dx;
                    if ((uint)nx >= (uint)w) continue;
                    int j = ny * w + nx;
                    if (_edges[j] == 1) { _edges[j] = 2; _stack[top++] = j; }
                }
            }
        }
        return (minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Fraction of perimeter positions with an edge pixel within a band inside the box. The band is 3 px or 2% of
    /// the card width, whichever is larger, so large cards with soft or textured frames still qualify.
    /// Rounded card corners are skipped (6% of each side) so they do not penalise real cards.
    /// </summary>
    private double PerimeterCoverage(RectF r, int w)
    {
        int x0 = (int)r.X, y0 = (int)r.Y, x1 = (int)r.Right - 1, y1 = (int)r.Bottom - 1;
        int skipX = Math.Max(1, (int)(r.Width * 0.06)), skipY = Math.Max(1, (int)(r.Height * 0.06));
        int band = Math.Max(3, (int)(r.Width * 0.02));
        int hits = 0, total = 0;
        for (int x = x0 + skipX; x <= x1 - skipX; x++)
        {
            total += 2;
            if (AnyEdge(x, y0, 0, 1, w, band)) hits++;
            if (AnyEdge(x, y1, 0, -1, w, band)) hits++;
        }
        for (int y = y0 + skipY; y <= y1 - skipY; y++)
        {
            total += 2;
            if (AnyEdge(x0, y, 1, 0, w, band)) hits++;
            if (AnyEdge(x1, y, -1, 0, w, band)) hits++;
        }
        return total == 0 ? 0 : (double)hits / total;
    }

    private bool AnyEdge(int x, int y, int dx, int dy, int w, int band)
    {
        for (int k = 0; k < band; k++)
            if (_edges[(y + dy * k) * w + (x + dx * k)] != 0) return true;
        return false;
    }

    /// <summary>
    /// Keeps the largest of any boxes that mostly overlap or are nested (e.g. a bordered art window inside a card).
    /// Sort is O(N log N); each candidate is checked only against kept boxes in the grid cells it touches.
    /// </summary>
    private List<RectF> SuppressNested(List<RectF> candidates)
    {
        candidates.Sort((a, b) => b.Area.CompareTo(a.Area));
        var kept = new List<RectF>();
        var grid = new SpatialGrid(cellSize: 64);
        foreach (var c in candidates)
        {
            bool suppressed = false;
            foreach (int k in grid.Query(c))
            {
                var o = kept[k];
                double inter = c.IntersectionArea(o);
                if (inter / c.Area > 0.6) { suppressed = true; break; }
            }
            if (suppressed) continue;
            grid.Insert(c, kept.Count);
            kept.Add(c);
            if (kept.Count >= _o.MaxCandidates) break;
        }
        kept.Sort((a, b) => a.Y != b.Y ? a.Y.CompareTo(b.Y) : a.X.CompareTo(b.X));
        return kept;
    }
}

/// <summary>Uniform grid over rectangles; lets overlap queries touch only nearby items instead of all N.</summary>
internal sealed class SpatialGrid(int cellSize)
{
    private readonly Dictionary<(int, int), List<int>> _cells = new();

    public void Insert(RectF r, int id)
    {
        foreach (var key in Cells(r))
        {
            if (!_cells.TryGetValue(key, out var list)) _cells[key] = list = new List<int>(2);
            list.Add(id);
        }
    }

    public IEnumerable<int> Query(RectF r)
    {
        var seen = new HashSet<int>();
        foreach (var key in Cells(r))
            if (_cells.TryGetValue(key, out var list))
                foreach (var id in list)
                    if (seen.Add(id)) yield return id;
    }

    private IEnumerable<(int, int)> Cells(RectF r)
    {
        int cx0 = (int)Math.Floor(r.X / cellSize), cy0 = (int)Math.Floor(r.Y / cellSize);
        int cx1 = (int)Math.Floor(r.Right / cellSize), cy1 = (int)Math.Floor(r.Bottom / cellSize);
        for (int cy = cy0; cy <= cy1; cy++)
            for (int cx = cx0; cx <= cx1; cx++)
                yield return (cx, cy);
    }
}
