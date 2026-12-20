using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Pipeline;

/// <summary>
/// A captured, downscaled frame. Screen coordinates = frame coordinates * <see cref="Scale"/> + origin.
/// <see cref="Chroma"/> holds the colour planes; without them cards are compared by brightness only.
/// </summary>
public sealed record Frame(GrayImage Image, double Scale, double OriginX, double OriginY, Chroma? Chroma = null);

/// <summary>Everything the overlay window needs to draw one card's badge or warning marks.</summary>
public sealed record OverlayItem(
    int TrackId,
    RectF ScreenRect,
    CardStatus Status,
    string? CardName,
    string Label,
    string? SubLabel,
    Rgb Color,
    bool FromAllDecks = false);

/// <summary>
/// frame -> detect rectangles -> fingerprint -> track -> identify (only new or changed cards) -> look up ratings ->
/// overlay items. Per frame cost: O(P) image passes for P pixels, plus O(N log N) for N card-shaped candidates
/// (sorting, tracking, BK-tree lookups that are logarithmic on average).
/// </summary>
public sealed class OverlayPipeline
{
    private readonly Func<GrayImage, IReadOnlyList<RectF>> _detect;
    private readonly CardIdentifier _identifier;
    private readonly CardTracker _tracker = new();
    private readonly object _gate = new();
    private CardIndex? _index;
    private volatile RatingsView _ratings = RatingsView.Empty;

    public OverlayPipeline(CardDetector? detector = null, CardIdentifier? identifier = null)
    {
        _detect = (detector ?? new CardDetector()).Detect;
        _identifier = identifier ?? new CardIdentifier();
    }

    /// <summary>For tests: a detector that can be made to miss cards on purpose.</summary>
    internal OverlayPipeline(Func<GrayImage, IReadOnlyList<RectF>> detect) : this() => _detect = detect;

    /// <summary>The set's reference cards. Swapping it (choosing another set) drops all cached identifications.</summary>
    public CardIndex? Index
    {
        get { lock (_gate) return _index; }
        set { lock (_gate) { _index = value; _tracker.Reset(); } }
    }

    /// <summary>Ratings for the chosen deck colours. Can be swapped at any time; labels update on the next frame.</summary>
    public RatingsView Ratings
    {
        get => _ratings;
        set => _ratings = value ?? RatingsView.Empty;
    }

    /// <summary>Is the card a missed track stands for still at its last place? One fingerprint, no search.</summary>
    private static bool StillThere(CardIndex index, Frame frame, Track track, Identification held)
    {
        var fp = CardFingerprint.Compute(frame.Image, track.Rect, frame.Chroma);
        return held.IsIdentified
            ? index.StillMatches(held.Name!, fp)
            : fp.Distance(track.Fingerprint) <= 20;
    }

    private long _frameNo;

    /// <summary>Frames a named card may fail to match before its label changes (3 frames = 0.75 s at 4 fps).</summary>
    internal const int ChangeFrames = 3;

    /// <summary>Identifications actually computed (not served from a track's cache). Exposed for tests/diagnostics.</summary>
    public int IdentifyCalls { get; private set; }

    public IReadOnlyList<OverlayItem> Process(Frame frame)
    {
        lock (_gate)
        {
            var index = _index;
            if (index is null) return [];
            var ratings = _ratings;

            var rects = _detect(frame.Image);
            var detections = new List<(RectF, CardFingerprint)>(rects.Count);
            foreach (var r in rects) detections.Add((r, CardFingerprint.Compute(frame.Image, r, frame.Chroma)));

            var items = new List<OverlayItem>(rects.Count);
            long frameNo = ++_frameNo;
            foreach (var track in _tracker.Update(detections))
            {
                if (track.Missed > 0)
                {
                    // Not detected this frame. Keep the label steady if the same card is still there; a card that has
                    // gone (picked, scrolled away, window closed) loses its label at once.
                    if (track.Identification is not { } held || !StillThere(index, frame, track, held))
                    {
                        _tracker.Drop(track);
                        continue;
                    }
                }
                else if (!track.HasIdentification || (track.Identification is not { IsIdentified: true } && frameNo >= track.RetryAt))
                {
                    var previous = track.ContentChanged ? track.Identification : null;
                    var (id, adjust) = Identify(index, frame, track);
                    track.HasIdentification = true;
                    track.ContentChanged = false;
                    if (previous is { IsIdentified: true } && id is not { IsIdentified: true })
                    {
                        // The card looks different but cannot be named anew: a hover glow, an animation, or a box that
                        // jumped to another outline for a moment. Keep the name while the card still fits it, or for
                        // a few frames, so the label does not blink; a real change wins after that.
                        if (index.StillMatches(previous.Name!, track.Fingerprint) || ++track.ChangeStreak < ChangeFrames)
                        {
                            (id, adjust) = (previous, track.DisplayRect);
                            if (track.ChangeStreak > 0) (track.HasIdentification, track.ContentChanged) = (false, true);
                        }
                        else track.ChangeStreak = 0;
                    }
                    else
                    {
                        track.ChangeStreak = 0;
                        if (previous is { IsIdentified: true } && id?.Name == previous.Name)
                            adjust = track.DisplayRect; // same card: keep its outline exactly where it was
                    }
                    (track.Identification, track.DisplayRect) = (id, adjust);
                    // Unnamed Magic cards may still be animating in: retry soon. Anything else: about once a second.
                    track.RetryAt = frameNo + (id is null ? 4 : 2);
                    IdentifyCalls++;
                }
                var shown = track.Identification;
                if (shown is null) continue; // card-shaped, but not a Magic card
                var rect = track.DisplayRect?.Invoke(track.StableRect) ?? track.StableRect;
                items.Add(ToItem(track.Id, rect.Scale(frame.Scale, frame.OriginX, frame.OriginY), shown, ratings));
            }
            // A "?" inside or over a named card is a second outline of that card (art window, text box): drop it.
            items.RemoveAll(u => u.Status == CardStatus.Unidentified &&
                items.Any(n => n.Status != CardStatus.Unidentified && u.ScreenRect.IntersectionArea(n.ScreenRect) > 0.3 * Math.Min(u.ScreenRect.Area, n.ScreenRect.Area)));
            return items;
        }
    }

    /// <summary>
    /// The detected box can be slightly off the real card: when a black border sits on a dark background only the
    /// border-to-frame edge is visible (box about 3.5% / 3% too small per side), and glows or shadows can shift it a
    /// little. The box is tried as found, grown by the border, and nudged by a few percent; the best answer wins
    /// (a named card beats "unnamed Magic card", which beats "not a card"; ties go to the closer art match).
    /// </summary>
    private (Identification?, Func<RectF, RectF>?) Identify(CardIndex index, Frame frame, Track track)
    {
        var best = _identifier.Identify(index, track.Fingerprint, track.Rect.Height * frame.Scale);
        Func<RectF, RectF>? bestAdjust = null;
        if (best is { IsIdentified: true, ArtDistance: <= 8 }) return (best, null); // clearly right
        foreach (var adjust in Adjustments)
        {
            var rect = adjust(track.Rect);
            var id = _identifier.Identify(index, CardFingerprint.Compute(frame.Image, rect, frame.Chroma), rect.Height * frame.Scale);
            if (Rank(id) > Rank(best)) (best, bestAdjust) = (id, adjust);
            if (best is { IsIdentified: true, ArtDistance: <= 8 }) break;
        }
        return (best, bestAdjust);

        static double Rank(Identification? i) => i is null ? 0
            : !i.IsIdentified ? 1 + i.FrameScore / 10
            : 3 + i.ColorSimilarity - i.ArtDistance / 100.0;
    }

    private static readonly Func<RectF, RectF>[] Adjustments =
    [
        WithBorder,
        r => Shift(r, -0.02, 0), r => Shift(r, 0.02, 0), r => Shift(r, 0, -0.02), r => Shift(r, 0, 0.02),
        r => Shift(WithBorder(r), 0, -0.015), r => Shift(WithBorder(r), 0, 0.015),
    ];

    internal static RectF WithBorder(RectF r) =>
        new(r.X - r.Width * 0.037, r.Y - r.Height * 0.029, r.Width * 1.074, r.Height * 1.058);

    private static RectF Shift(RectF r, double fx, double fy) => r with { X = r.X + r.Width * fx, Y = r.Y + r.Height * fy };

    internal static OverlayItem ToItem(int trackId, RectF screen, Identification id, RatingsView ratings)
    {
        if (!id.IsIdentified)
            return new OverlayItem(trackId, screen, CardStatus.Unidentified, null, "?", null, Grades.Unidentified);
        var shown = ratings.For(id.Name!);
        if (shown?.Rating is { Grade: { } grade, GihWinRate: { } wr })
            return new OverlayItem(trackId, screen, CardStatus.Rated, id.Name, grade.ToDisplay(), $"{wr * 100:0.0}%",
                grade.ToColor(), shown.FromAllDecks);
        return new OverlayItem(trackId, screen, CardStatus.NoRatingData, id.Name, "n/a", null, Grades.NoData);
    }
}
