using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Detection;

/// <summary>A reference card for the selected set, fingerprinted from its Scryfall image.</summary>
public sealed record ReferenceCard(string Name, CardFingerprint Fingerprint);

public enum CardStatus
{
    /// <summary>Matched to a card in the set and 17Lands has a grade for it.</summary>
    Rated,
    /// <summary>Matched, but 17Lands has too few games to grade it (or it is a basic land).</summary>
    NoRatingData,
    /// <summary>Looks like an MTG card but could not be matched: shown with warning corner marks.</summary>
    Unidentified,
}

/// <summary>Result of identifying one rectangle. <see cref="Name"/> is null for an unidentified Magic card.</summary>
public sealed record Identification(string? Name, int ArtDistance, float ColorSimilarity, double FrameScore)
{
    public bool IsIdentified => Name is not null;
}

public sealed class IdentifierOptions
{
    /// <summary>Art-hash radius (out of 64) for the shortlist of candidate cards.</summary>
    public int ShortlistRadius { get; set; } = 24;
    /// <summary>Art-hash distance at which a match is accepted on shape alone (colour may be off, e.g. foil glare).</summary>
    public int StrongArtDistance { get; set; } = 12;
    /// <summary>Colour similarity needed for shortlist matches that are not strong on shape alone.</summary>
    public float MinColorSimilarity { get; set; } = 0.80f;
    /// <summary>Correlation with the set's average card frame above which an unmatched rectangle counts as an MTG card.</summary>
    public double MinFrameScore { get; set; } = 0.55;
    /// <summary>Sanity floor for matched cards so a chance hash collision on a photo cannot produce an overlay.</summary>
    public double MinMatchedFrameScore { get; set; } = 0.10;
    /// <summary>
    /// Colour agreement at which a strong art match is trusted whatever the frame looks like: borderless and showcase
    /// printings, Special Guests, and MTG Arena's double-faced cards (flip badge over the frame) do not resemble the
    /// set's regular frame, but their art still matches its own picture closely in shape and colour.
    /// </summary>
    public float FrameFreeColorSimilarity { get; set; } = 0.60f;
    /// <summary>
    /// Frame correlation needed for a match that rests on colour rather than a strong art-hash match. Real Magic
    /// frames score about 0.75-0.95; other games' cards with similar-looking art score far lower.
    /// </summary>
    public double MinColorMatchFrameScore { get; set; } = 0.40;
    /// <summary>
    /// How far (0-255) an unmatched rectangle's border brightness may be from the set's typical (black) border before it
    /// is treated as some other kind of card. Not applied to matched cards, whose art already proves what they are.
    /// </summary>
    public int MaxBorderDifference { get; set; } = 50;
    /// <summary>Extra border tolerance for small cards, fading out at <see cref="SmallCardHeight"/>.</summary>
    public int SmallCardBorderSlack { get; set; } = 40;
    public double SmallCardHeight { get; set; } = 100;
    /// <summary>
    /// Smallest card height (screen pixels) that gets "?" marks when it cannot be named. Smaller card-shaped things
    /// (desktop icons, thumbnails) are left alone; small cards that can be named are still labelled.
    /// </summary>
    public double MinUnidentifiedHeight { get; set; } = 70;
    /// <summary>
    /// Below this height (screen pixels) a name needs every test at once (strong art match, agreeing colours and a
    /// clearly Magic frame): at icon size the art is a few pixels, and desktop icons can match by chance.
    /// </summary>
    public double SmallCardStrictHeight { get; set; } = 60;
}

/// <summary>
/// The reference cards of one set: a BK-tree over art hashes (O(M) storage, sub-linear shortlist queries) and the
/// set's average frame layout and border brightness for spotting Magic cards that cannot be named.
/// </summary>
public sealed class CardIndex
{
    private readonly BkTree<ReferenceCard> _tree = new((a, b) => a.Fingerprint.ArtDistance(b.Fingerprint));

    public string SetCode { get; }
    public float[] FrameTemplate { get; }
    public byte TypicalBorder { get; }
    public int ReferenceCount => _tree.Count;

    private readonly Dictionary<string, List<CardFingerprint>> _byName = new(StringComparer.Ordinal);

    public CardIndex(string setCode, IEnumerable<ReferenceCard> references)
    {
        SetCode = setCode;
        var refs = references.ToList();
        foreach (var r in refs)
        {
            _tree.Add(r);
            if (!_byName.TryGetValue(r.Name, out var prints)) _byName[r.Name] = prints = new();
            prints.Add(r.Fingerprint);
        }
        FrameTemplate = BuildTemplate(refs);
        var borders = refs.Select(r => r.Fingerprint.Border).Order().ToList();
        TypicalBorder = borders.Count == 0 ? (byte)0 : borders[borders.Count / 2];
    }

    public List<(ReferenceCard Card, int Distance)> Shortlist(CardFingerprint fp, int radius) =>
        _tree.FindWithin(new ReferenceCard("", fp), radius);

    /// <summary>
    /// True when <paramref name="fp"/> still looks like one of the printings of <paramref name="name"/>: looser than a
    /// fresh identification, because the card was already named and only needs confirming.
    /// </summary>
    public bool StillMatches(string name, CardFingerprint fp, int maxArtDistance = 20, float minColor = 0.7f) =>
        _byName.TryGetValue(name, out var prints)
        && prints.Any(p => fp.ArtDistance(p) <= maxArtDistance || fp.ColorSimilarity(p) >= minColor);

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
    /// Names the card from its art: a shortlist by art-hash distance, then the candidate whose art colours agree best.
    /// Returns an unnamed identification for an unmatched rectangle that looks like a Magic card, and null for
    /// anything else (another game's card, a window, a photo...). <paramref name="pixelHeight"/> is the card's height
    /// in the analysed frame.
    /// </summary>
    public Identification? Identify(CardIndex index, CardFingerprint fp, double pixelHeight = double.MaxValue)
    {
        double frame = index.FrameScore(fp);
        double small = Math.Clamp(1 - pixelHeight / _o.SmallCardHeight, 0, 1);
        double borderTolerance = _o.MaxBorderDifference + _o.SmallCardBorderSlack * small;
        {
            ReferenceCard? best = null;
            int bestD = int.MaxValue;
            float bestC = -1;
            foreach (var (card, d) in index.Shortlist(fp, _o.ShortlistRadius))
            {
                float color = fp.ColorSimilarity(card.Fingerprint);
                bool strong = d <= _o.StrongArtDistance;
                // A strong art match needs a Magic-like frame, or else colours that agree too (special frames).
                // A weaker art match must also look like this Magic card: its frame and its border colour.
                // (Not for tiny boxes: at icon size the art is a few pixels and any match can be chance.)
                bool frameFree = color >= _o.FrameFreeColorSimilarity && pixelHeight >= _o.MinUnidentifiedHeight;
                bool accepted = pixelHeight < _o.SmallCardStrictHeight
                    ? strong && color >= _o.MinColorSimilarity && frame >= _o.MinFrameScore
                    : (strong && (frame >= _o.MinMatchedFrameScore || frameFree))
                    || (color >= _o.MinColorSimilarity && frame >= _o.MinColorMatchFrameScore
                        && Math.Abs(fp.Border - card.Fingerprint.Border) <= borderTolerance);
                // Prefer agreement on both shape and colour: score = colour minus a penalty per differing hash bit.
                if (accepted && (best is null || color - d * 0.01f > bestC - bestD * 0.01f))
                    (best, bestD, bestC) = (card, d, color);
            }
            if (best is not null) return new Identification(best.Name, bestD, bestC, frame);
        }

        bool mtgBorder = Math.Abs(fp.Border - index.TypicalBorder) <= borderTolerance;
        return frame >= _o.MinFrameScore && mtgBorder && pixelHeight >= _o.MinUnidentifiedHeight ? new Identification(null, int.MaxValue, 0, frame) : null;
    }
}
