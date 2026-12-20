using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Detection;

public sealed class Track
{
    public int Id { get; init; }
    /// <summary>The latest detected box (or the last one, while the card is missed).</summary>
    public RectF Rect { get; set; }
    /// <summary>The box the overlay draws: follows <see cref="Rect"/> but ignores small wobbles, so outlines stay still.</summary>
    public RectF StableRect { get; set; }
    public CardFingerprint Fingerprint { get; set; } = null!;
    /// <summary>Cached identification; replaced only when the card's content changes (e.g. a new pack in the same slot).</summary>
    public Identification? Identification { get; set; }
    public bool HasIdentification { get; set; }
    /// <summary>Set when the content changed: the next identification may keep the old name if it still fits.</summary>
    public bool ContentChanged { get; set; }
    /// <summary>Consecutive identifications that disagreed with the card's established name.</summary>
    public int ChangeStreak { get; set; }
    /// <summary>Frame number from which an unnamed or rejected shape is identified again.</summary>
    public long RetryAt { get; set; }
    /// <summary>Correction from the detected box to the card's true outline, found while identifying (null = none).</summary>
    public Func<RectF, RectF>? DisplayRect { get; set; }
    /// <summary>Consecutive frames in which no detection matched this track.</summary>
    public int Missed { get; set; }
    /// <summary>Frames in which this track has been detected; a track is drawn from its first frame.</summary>
    public int Seen { get; set; }
}

/// <summary>
/// Associates detections between frames so a card keeps its identity (and its cached identification) while it
/// moves or animates. Candidate pairs come from a spatial grid, are sorted by IoU (O(N log N)) and assigned greedily.
/// A card that is not detected for a few frames is kept (the pipeline checks it is still there before drawing it),
/// so one missed detection does not make its label blink.
/// </summary>
public sealed class CardTracker
{
    private readonly List<Track> _tracks = new();
    private int _nextId = 1;

    /// <summary>Frames a card may go undetected before its track is dropped (8 frames = 2 s at 4 fps).</summary>
    public int MaxMissedFrames { get; set; } = 8;
    public double MinIoU { get; set; } = 0.3;
    /// <summary>If a tracked card's fingerprint changes by more than this, the card may have been replaced.</summary>
    public int ContentChangedDistance { get; set; } = 14;
    /// <summary>A new box overlapping the drawn one at least this much is treated as the same position (no jitter).</summary>
    public double StableIoU { get; set; } = 0.85;

    public IReadOnlyList<Track> Tracks => _tracks;

    public void Reset() => _tracks.Clear();

    /// <summary>Ends a missed track at once (its card is no longer on screen).</summary>
    public void Drop(Track track) => track.Missed = int.MaxValue / 2;

    public IReadOnlyList<Track> Update(IReadOnlyList<(RectF Rect, CardFingerprint Fingerprint)> detections)
    {
        var grid = new SpatialGrid(cellSize: 128);
        for (int t = 0; t < _tracks.Count; t++) grid.Insert(_tracks[t].Rect, t);

        var pairs = new List<(double IoU, int Det, int Track)>();
        for (int d = 0; d < detections.Count; d++)
            foreach (int t in grid.Query(detections[d].Rect))
            {
                var (a, b) = (detections[d].Rect, _tracks[t].Rect);
                double iou = a.IoU(b), size = a.Area / Math.Max(1, b.Area);
                // A box of a very different size is something else (e.g. a box spanning several cards), not this card.
                if (iou >= MinIoU && size is > 0.6 and < 1.65) pairs.Add((iou, d, t));
            }
        pairs.Sort((a, b) => b.IoU.CompareTo(a.IoU));

        var detUsed = new bool[detections.Count];
        var trackUsed = new bool[_tracks.Count];
        foreach (var (_, d, t) in pairs)
        {
            if (detUsed[d] || trackUsed[t]) continue;
            detUsed[d] = trackUsed[t] = true;
            var track = _tracks[t];
            var (rect, fp) = detections[d];
            if (track.Fingerprint.Distance(fp) > ContentChangedDistance && track.HasIdentification)
            {
                track.HasIdentification = false;
                track.ContentChanged = true;
            }
            track.Rect = rect;
            if (rect.IoU(track.StableRect) < StableIoU) track.StableRect = rect;
            track.Fingerprint = fp;
            track.Missed = 0;
            track.Seen++;
        }

        var survivors = new List<Track>(_tracks.Count + detections.Count);
        for (int t = 0; t < _tracks.Count; t++)
        {
            var track = _tracks[t];
            if (!trackUsed[t] && ++track.Missed > MaxMissedFrames) continue;
            survivors.Add(track);
        }
        for (int d = 0; d < detections.Count; d++)
            if (!detUsed[d])
            {
                var (rect, fp) = detections[d];
                survivors.Add(new Track { Id = _nextId++, Rect = rect, StableRect = rect, Fingerprint = fp, Seen = 1 });
            }

        _tracks.Clear();
        _tracks.AddRange(survivors);
        return _tracks;
    }
}
