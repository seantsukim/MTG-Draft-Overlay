using DraftOverlay.Core.Data;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Detection;

/// <summary>A reference card for the selected set, fingerprinted from its Scryfall image.</summary>
public sealed record ReferenceCard(string Name, CardFingerprint Fingerprint);

public enum CardStatus
{
    /// <summary>Matched to a card in the set and 17Lands has a grade for it.</summary>
    Rated,
    /// <summary>Matched, but 17Lands has too few games to grade it (or no data at all).</summary>
    NoRatingData,
    /// <summary>Looks like an MTG card but could not be matched: shown with a warning outline.</summary>
    Unidentified,
}

public sealed record Identification(CardStatus Status, string? Name, CardRating? Rating, int Distance, double FrameScore);

public sealed class IdentifierOptions
{
    /// <summary>
    /// Max combined Hamming distance (out of 128) to accept a match. The same card typically lands at 2-22 (worst at
    /// tiny sizes); a different card with the same frame lands around 32-45, and unrelated images around 64.
    /// </summary>
    public int MaxMatchDistance { get; set; } = 28;
    /// <summary>Correlation with the set's average card frame above which an unmatched rectangle is treated as an MTG card.</summary>
    public double MinFrameScore { get; set; } = 0.55;
    /// <summary>
    /// How far (0-255) a rectangle's border brightness may be from the set's typical border before it is considered a
    /// different kind of card. MTG borders are black; most other games use yellow, white or silver borders.
    /// </summary>
    public int MaxBorderDifference { get; set; } = 50;
    /// <summary>
    /// Extra border tolerance for small cards, where the border is only a pixel or two wide and blends with the
    /// background. Added in full at 0 px height, fading to nothing at <see cref="SmallCardHeight"/>.
    /// </summary>
    public int SmallCardBorderSlack { get; set; } = 40;
    public double SmallCardHeight { get; set; } = 100;
    /// <summary>Sanity floor for matched cards so a hash collision on, e.g., a photo cannot produce an overlay.</summary>
    public double MinMatchedFrameScore { get; set; } = 0.15;
}

/// <summary>
/// Everything needed to identify cards of one set: a BK-tree of reference fingerprints (O(M) storage, sub-linear
/// queries), the set's average frame layout, and ratings keyed by name.
/// </summary>
public sealed class CardIndex
{
    private readonly BkTree<ReferenceCard> _tree = new((a, b) => a.Fingerprint.Distance(b.Fingerprint));
    private readonly Dictionary<string, CardRating> _ratings;

    public string SetCode { get; }
    public float[] FrameTemplate { get; }
    /// <summary>Median border brightness of the set's reference images (near-black for normal MTG cards).</summary>
    public byte TypicalBorder { get; }
    public int ReferenceCount => _tree.Count;

    public CardIndex(string setCode, IEnumerable<ReferenceCard> references, IEnumerable<CardRating> ratings)
    {
        SetCode = setCode;
        var refs = references.ToList();
        foreach (var r in refs) _tree.Add(r);
        _ratings = new Dictionary<string, CardRating>();
        foreach (var r in ratings) _ratings.TryAdd(r.Key, r);
        FrameTemplate = BuildTemplate(refs);
        var borders = refs.Select(r => r.Fingerprint.Border).Order().ToList();
        TypicalBorder = borders.Count == 0 ? (byte)0 : borders[borders.Count / 2];
    }

    public CardRating? RatingFor(string name) => _ratings.GetValueOrDefault(CardRating.NameKey(name));

    public (ReferenceCard? Card, int Distance) Nearest(CardFingerprint fp, int maxDistance)
    {
        var (item, d, found) = _tree.FindNearest(new ReferenceCard("", fp), maxDistance);
        return found ? (item, d) : (null, int.MaxValue);
    }

    /// <summary>Pearson correlation between a candidate's layout thumbnail and the set's mean card layout.</summary>
    public double FrameScore(CardFingerprint fp)
    {
        if (FrameTemplate.Length == 0) return 0;
        double dot = 0;
        for (int i = 0; i < FrameTemplate.Length; i++) dot += fp.Layout[i] * FrameTemplate[i];
        return dot / FrameTemplate.Length;
    }

    private static float[] BuildTemplate(List<ReferenceCard> refs)
    {
        if (refs.Count == 0) return [];
        int n = refs[0].Fingerprint.Layout.Length;
        var mean = new double[n];
        foreach (var r in refs)
            for (int i = 0; i < n; i++) mean[i] += r.Fingerprint.Layout[i];
        // Re-standardize the mean so the dot product above is a true correlation.
        double m = mean.Average();
        double sd = Math.Sqrt(mean.Sum(v => (v - m) * (v - m)) / n);
        if (sd < 1e-9) sd = 1;
        return mean.Select(v => (float)((v - m) / sd)).ToArray();
    }
}

public sealed class CardIdentifier
{
    private readonly IdentifierOptions _o;

    public CardIdentifier(IdentifierOptions? options = null) => _o = options ?? new IdentifierOptions();

    /// <summary>
    /// Returns null when the rectangle is not an MTG card (another game's card, a window, a photo...).
    /// <paramref name="pixelHeight"/> is the card's height in the analysed frame.
    /// </summary>
    public Identification? Identify(CardIndex index, CardFingerprint fp, double pixelHeight = double.MaxValue)
    {
        double small = Math.Clamp(1 - pixelHeight / _o.SmallCardHeight, 0, 1);
        double borderTolerance = _o.MaxBorderDifference + _o.SmallCardBorderSlack * small;
        double frame = index.FrameScore(fp);
        var (card, distance) = index.Nearest(fp, _o.MaxMatchDistance);
        // A match must also agree on the border, so a different game's card cannot borrow an MTG card's identity.
        if (card is not null && frame >= _o.MinMatchedFrameScore &&
            Math.Abs(fp.Border - card.Fingerprint.Border) <= borderTolerance)
        {
            var rating = index.RatingFor(card.Name);
            var status = rating?.Grade is not null && rating.GihWinRate is not null ? CardStatus.Rated : CardStatus.NoRatingData;
            return new Identification(status, card.Name, rating, distance, frame);
        }
        bool mtgBorder = Math.Abs(fp.Border - index.TypicalBorder) <= borderTolerance;
        return frame >= _o.MinFrameScore && mtgBorder
            ? new Identification(CardStatus.Unidentified, null, null, distance, frame)
            : null;
    }
}
