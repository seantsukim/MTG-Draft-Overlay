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
    /// <summary>
    /// Perimeter coverage needed for a box found from a pair of vertical sides (rather than a closed outline). Higher
    /// than <see cref="MinPerimeterCoverage"/> because such a box is a guess that the outline must confirm.
    /// </summary>
    public double MinSidePairCoverage { get; set; } = 0.6;
    /// <summary>Smallest card height for side-pair proposals: below it, lines inside card art pair up too easily.</summary>
    public int MinSidePairHeight { get; set; } = 80;
    /// <summary>Missing pixels tolerated inside a vertical side (anti-aliasing, a dark spot on the border).</summary>
    public int MaxSideGap { get; set; } = 3;
    /// <summary>Upper bound on candidates per frame so a pathological screen cannot blow up the work.</summary>
    public int MaxCandidates { get; set; } = 64;
}

/// <summary>
/// Finds card-shaped rectangles in a grayscale frame.
///   1. Sobel edge map, O(P) for P pixels.
///   2. 8-connected components of edge pixels (iterative flood fill), O(P). A card's outline is one closed loop, so
///      its component's bounding box is the card, whatever its size on screen.
///   3. Keep boxes with a card aspect ratio whose perimeter really is an edge (rejects blobs of text, icons, etc.).
///   4. Second proposal pass for cards whose outline touches something else (a flip-arrow badge on the border, a
///      glow, a neighbouring panel) and so is merged into a bigger component: long vertical edge runs, O(P), are
///      paired with a run one card-width away, and the box between them is kept if its outline is really there.
///   5. Suppress boxes nested inside a bigger accepted card, sorted by area: O(N log N) for N candidates.
/// This step only says "card-shaped"; <see cref="CardIdentifier"/> decides whether it is an MTG card.
/// </summary>
public sealed class CardDetector
{
    private readonly DetectorOptions _o;
    // Reused buffers: memory is O(P) and steady-state detection allocates almost nothing.
    private byte[] _edges = [];
    private byte[] _vertical = [];
    private int[] _stack = [];

    public CardDetector(DetectorOptions? options = null) => _o = options ?? new DetectorOptions();

    public IReadOnlyList<RectF> Detect(GrayImage img)
    {
        int w = img.Width, h = img.Height;
        if (w < 3 || h < 3) return [];
        BuildEdgeMap(img);

        var candidates = new List<RectF>();
        var guesses = new List<RectF>();
        var px = img.Pixels;
        for (int start = 0; start < w * h; start++)
        {
            if (_edges[start] != 1) continue;
            var (minX, minY, maxX, maxY) = FloodFill(start, w, h);
            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            if (bh < _o.MinCardHeight) continue;
            double aspect = (double)bw / bh;
            if (aspect > _o.CardAspect + _o.AspectTolerance && bh < h * 0.9)
            {
                // Cards side by side whose outlines touch (a flip badge reaching into the gap) form one wide shape.
                SplitWide(minX, minY, maxX, maxY, w, guesses);
                continue;
            }
            if (Math.Abs(aspect - _o.CardAspect) > _o.AspectTolerance) continue;
            var rect = new RectF(minX, minY, bw, bh);
            if (PerimeterCoverage(rect, w) < _o.MinPerimeterCoverage) continue;
            candidates.Add(rect);
        }
        ProposeFromSides(w, h, candidates, guesses);
        // A guess (split piece or side pair) must not cover a card already found from its closed outline: such a box
        // spans parts of several cards and would hide the real one.
        foreach (var g in guesses)
        {
            bool coversKnown = false;
            foreach (var c in candidates)
                if (g.IntersectionArea(c) > 0.3 * Math.Min(c.Area, g.Area)) { coversKnown = true; break; }
            if (!coversKnown) candidates.Add(g);
        }
        return SuppressNested(candidates);
    }

    private void BuildEdgeMap(GrayImage img)
    {
        int w = img.Width, h = img.Height, n = w * h;
        if (_edges.Length < n) { _edges = new byte[n]; _vertical = new byte[n]; _stack = new int[n]; }
        Array.Clear(_edges, 0, n);
        Array.Clear(_vertical, 0, n);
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
                if (Math.Abs(gx) + Math.Abs(gy) >= t)
                {
                    _edges[i] = 1;
                    if (Math.Abs(gx) > Math.Abs(gy)) _vertical[i] = 1;
                }
            }
        }
    }

    /// <summary>
    /// Cuts a too-wide shape into cards: from the left, the next cut is the column with the fewest edge pixels where a
    /// card of this height could end (the gap between two cards). Each piece is trimmed to its edges and kept if it is
    /// card-shaped with a real outline. O(area of the shape).
    /// </summary>
    private void SplitWide(int minX, int minY, int maxX, int maxY, int w, List<RectF> candidates)
    {
        int height = maxY - minY + 1;
        var columns = new int[maxX - minX + 1];
        for (int y = minY; y <= maxY; y++)
        {
            int row = y * w;
            for (int x = minX; x <= maxX; x++)
                if (_edges[row + x] != 0) columns[x - minX]++;
        }
        int lowWidth = (int)(height * (_o.CardAspect - _o.AspectTolerance));
        int highWidth = (int)Math.Ceiling(height * (_o.CardAspect + _o.AspectTolerance));
        // A card's own sides are edges along most of its height; a badge or glow beside it is much shorter.
        int side = height / 3;
        int left = 0;
        while (left < columns.Length && columns[left] < side) left++;
        while (columns.Length - left >= lowWidth)
        {
            int from = left + lowWidth, to = Math.Min(columns.Length - 1, left + highWidth + 4);
            int cut = columns.Length - 1;
            if (from <= to && to < columns.Length - 1)
            {
                cut = from;
                for (int x = from; x <= to; x++) if (columns[x] < columns[cut]) cut = x;
            }
            int right = cut;
            while (right > left && columns[right] < side) right--;
            if (Trimmed(minX + left, minX + right, minY, maxY, w) is { } piece
                && Math.Abs(piece.Width / piece.Height - _o.CardAspect) <= _o.AspectTolerance
                && PerimeterCoverage(piece, w) >= _o.MinPerimeterCoverage)
                candidates.Add(piece);
            left = cut + 1;
            while (left < columns.Length && columns[left] < side) left++;
        }
    }

    /// <summary>The box between two columns, with rows above and below the card's own top and bottom edges removed.</summary>
    private RectF? Trimmed(int x0, int x1, int y0, int y1, int w)
    {
        int width = x1 - x0 + 1, edge = width / 3;
        int RowCount(int y)
        {
            int n = 0, row = y * w;
            for (int x = x0; x <= x1; x++) if (_edges[row + x] != 0) n++;
            return n;
        }
        while (y0 < y1 && RowCount(y0) < edge) y0++;
        while (y1 > y0 && RowCount(y1) < edge) y1--;
        return y1 - y0 + 1 >= _o.MinCardHeight ? new RectF(x0, y0, width, y1 - y0 + 1) : null;
    }

    /// <summary>
    /// Finds vertical edge runs at least a card tall (allowing a 1 px wobble and short gaps), then pairs each with a
    /// run about one card-width to its right or left. Either side may be the broken one, so each run is tried as a
    /// full side in both directions. O(P) for the runs plus O(S x columns in the width window) for S runs.
    /// </summary>
    private void ProposeFromSides(int w, int h, List<RectF> candidates, List<RectF> guesses)
    {
        int fromOutlines = candidates.Count;
        var runs = new List<(int Y0, int Y1)>?[w];
        int minLen = Math.Max(_o.MinCardHeight, _o.MinSidePairHeight);
        for (int x = 1; x < w - 1; x++)
        {
            int start = -1, last = -1;
            for (int y = 0; y <= h; y++)
            {
                bool on = y < h && (_vertical[y * w + x] | _vertical[y * w + x - 1] | _vertical[y * w + x + 1]) != 0;
                if (on)
                {
                    if (start < 0 || y - last > _o.MaxSideGap + 1) { Close(); start = y; }
                    last = y;
                }
            }
            Close();

            void Close()
            {
                if (start >= 0 && last - start + 1 >= minLen && !Duplicate(runs[x - 1], start, last) && !Inside(x, start, last))
                    (runs[x] ??= new()).Add((start, last));
                start = -1;
            }
        }

        // The same side shows up in two or three neighbouring columns; one copy is enough.
        static bool Duplicate(List<(int Y0, int Y1)>? previous, int y0, int y1)
        {
            if (previous is null) return false;
            foreach (var (p0, p1) in previous)
                if (Math.Abs(p0 - y0) <= 2 && Math.Abs(p1 - y1) <= 2) return true;
            return false;
        }

        // Lines inside a card already found (its art and text boxes) cannot be the side of another card.
        bool Inside(int x, int y0, int y1)
        {
            for (int k = 0; k < fromOutlines; k++)
            {
                var c = candidates[k];
                if (x > c.X + 3 && x < c.Right - 4 && y0 >= c.Y - 2 && y1 <= c.Bottom + 2) return true;
            }
            return false;
        }

        double lowAspect = _o.CardAspect - _o.AspectTolerance, highAspect = _o.CardAspect + _o.AspectTolerance;
        for (int x = 0; x < w; x++)
        {
            if (runs[x] is not { } list) continue;
            foreach (var (y0, y1) in list)
            {
                int len = y1 - y0 + 1;
                int near = (int)(len * lowAspect), far = (int)Math.Ceiling(len * highAspect);
                TryPair(x, y0, y1, x + near, Math.Min(w - 1, x + far));          // this run as the left side
                TryPair(x, y0, y1, Math.Max(0, x - far), x - near);              // this run as the right side
            }
        }

        void TryPair(int x, int y0, int y1, int from, int to)
        {
            int len = y1 - y0 + 1;
            for (int ox = from; ox <= to; ox++)
            {
                if (runs[ox] is not { } others) continue;
                foreach (var (oy0, oy1) in others)
                {
                    int overlap = Math.Min(y1, oy1) - Math.Max(y0, oy0) + 1;
                    if (overlap < len / 2) continue;
                    // The longer side is the complete one; the other may be cut by a badge.
                    var (top, bottom) = oy1 - oy0 > len ? (oy0, oy1) : (y0, y1);
                    int left = Math.Min(x, ox), right = Math.Max(x, ox);
                    var rect = new RectF(left, top, right - left + 1, bottom - top + 1);
                    double aspect = rect.Width / rect.Height;
                    if (aspect < lowAspect || aspect > highAspect) continue;
                    // A card already found from its closed outline is more exact than a guess from its sides.
                    bool known = false;
                    for (int k = 0; k < fromOutlines && !known; k++) known = candidates[k].IoU(rect) > 0.5;
                    if (known) continue;
                    // A box spanning a card plus the gap to its neighbour has a hole in its top and bottom edges.
                    if (!Unbroken(rect, (int)rect.Y, w) || !Unbroken(rect, (int)rect.Bottom - 1, w)) continue;
                    if (PerimeterCoverage(rect, w) >= _o.MinSidePairCoverage) guesses.Add(rect);
                }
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

    /// <summary>True when a horizontal side of the box has no stretch without edges longer than 6% of its width.</summary>
    private bool Unbroken(RectF r, int y, int w)
    {
        int x0 = (int)r.X, x1 = (int)r.Right - 1, skip = Math.Max(1, (int)(r.Width * 0.06));
        int maxGap = Math.Max(3, (int)(r.Width * 0.06)), gap = 0;
        int dy = y <= r.Y ? 1 : -1, band = Math.Max(3, (int)(r.Width * 0.02));
        for (int x = x0 + skip; x <= x1 - skip; x++)
        {
            gap = AnyEdge(x, y, 0, dy, w, band) ? 0 : gap + 1;
            if (gap > maxGap) return false;
        }
        return true;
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
