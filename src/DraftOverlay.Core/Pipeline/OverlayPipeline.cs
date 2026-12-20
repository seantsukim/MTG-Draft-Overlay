using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Pipeline;

/// <summary>
/// A captured, downscaled frame. Screen coordinates = frame coordinates * <see cref="Scale"/> + origin.
/// </summary>
public sealed record Frame(GrayImage Image, double Scale, double OriginX, double OriginY);

/// <summary>Everything the overlay window needs to draw one card's badge or warning outline.</summary>
public sealed record OverlayItem(
    int TrackId,
    RectF ScreenRect,
    CardStatus Status,
    string? CardName,
    string Label,
    string? SubLabel,
    Rgb Color);

/// <summary>
/// frame -> detect rectangles -> fingerprint -> track -> identify (only new or changed cards) -> overlay items.
/// Per frame cost: O(P) image passes for P pixels, plus O(N log N) for N card-shaped candidates
/// (sorting, tracking, BK-tree lookups that are logarithmic on average).
/// </summary>
public sealed class OverlayPipeline
{
    private readonly CardDetector _detector;
    private readonly CardIdentifier _identifier;
    private readonly CardTracker _tracker = new();
    private readonly object _gate = new();
    private CardIndex? _index;

    public OverlayPipeline(CardDetector? detector = null, CardIdentifier? identifier = null)
    {
        _detector = detector ?? new CardDetector();
        _identifier = identifier ?? new CardIdentifier();
    }

    /// <summary>The set currently in use. Swapping it (choosing another set) drops all cached identifications.</summary>
    public CardIndex? Index
    {
        get { lock (_gate) return _index; }
        set { lock (_gate) { _index = value; _tracker.Reset(); } }
    }

    /// <summary>Identifications actually computed (not served from a track's cache). Exposed for tests/diagnostics.</summary>
    public int IdentifyCalls { get; private set; }

    public IReadOnlyList<OverlayItem> Process(Frame frame)
    {
        lock (_gate)
        {
            var index = _index;
            if (index is null) return [];

            var rects = _detector.Detect(frame.Image);
            var detections = new List<(RectF, CardFingerprint)>(rects.Count);
            foreach (var r in rects) detections.Add((r, CardFingerprint.Compute(frame.Image, r)));

            var items = new List<OverlayItem>(rects.Count);
            foreach (var track in _tracker.Update(detections))
            {
                if (track.Missed > 0) continue;
                // Unidentified cards are retried every frame (the card may still be animating in).
                if (!track.HasIdentification || track.Identification?.Status == CardStatus.Unidentified)
                {
                    (track.Identification, track.UseOuterRect) = Identify(index, frame.Image, track);
                    track.HasIdentification = true;
                    IdentifyCalls++;
                }
                var id = track.Identification;
                if (id is null) continue; // card-shaped, but not a Magic card
                var rect = track.UseOuterRect ? WithBorder(track.Rect) : track.Rect;
                items.Add(ToItem(track.Id, rect.Scale(frame.Scale, frame.OriginX, frame.OriginY), id));
            }
            return items;
        }
    }

    /// <summary>
    /// When a black card border sits on a dark background, only the edge between border and frame is visible and the
    /// detected box is the card minus its border (about 3.5% of width and 3% of height per side). Both boxes are tried
    /// and the better identification wins: a real match beats "unidentified", which beats "not a card"; ties go to
    /// the lower hash distance.
    /// </summary>
    private (Identification?, bool UseOuter) Identify(CardIndex index, GrayImage image, Track track)
    {
        var inner = _identifier.Identify(index, track.Fingerprint, track.Rect.Height);
        if (inner is { Status: not CardStatus.Unidentified, Distance: <= 8 }) return (inner, false); // clearly right
        var outerRect = WithBorder(track.Rect);
        var outer = _identifier.Identify(index, CardFingerprint.Compute(image, outerRect), outerRect.Height);
        return Rank(outer) > Rank(inner) ? (outer, true) : (inner, false);

        static double Rank(Identification? i) => i is null ? 0
            : i.Status == CardStatus.Unidentified ? 1 + i.FrameScore / 10
            : 3 - i.Distance / 1000.0;
    }

    internal static RectF WithBorder(RectF r) =>
        new(r.X - r.Width * 0.037, r.Y - r.Height * 0.029, r.Width * 1.074, r.Height * 1.058);

    internal static OverlayItem ToItem(int trackId, RectF screen, Identification id) => id.Status switch
    {
        CardStatus.Rated => new OverlayItem(trackId, screen, id.Status, id.Name,
            id.Rating!.Grade!.Value.ToDisplay(),
            $"{id.Rating.GihWinRate!.Value * 100:0.0}%",
            id.Rating.Grade.Value.ToColor()),
        CardStatus.NoRatingData => new OverlayItem(trackId, screen, id.Status, id.Name,
            "--", id.Rating?.GihWinRate is double wr ? $"{wr * 100:0.0}%" : "no data", Grades.NoData),
        _ => new OverlayItem(trackId, screen, id.Status, null, "?", "not recognized", Grades.Unidentified),
    };
}
