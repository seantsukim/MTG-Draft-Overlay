using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Detection;

public sealed class Track
{
    public int Id { get; init; }
    public RectF Rect { get; set; }
    public CardFingerprint Fingerprint { get; set; } = null!;
    /// <summary>Cached identification; cleared when the card's content changes (e.g. a new pack in the same slot).</summary>
    public Identification? Identification { get; set; }
    public bool HasIdentification { get; set; }
    /// <summary>Correction from the detected box to the card's true outline, found while identifying (null = none).</summary>
    public Func<RectF, RectF>? DisplayRect { get; set; }
    public int Missed { get; set; }
}

/// <summary>
/// Associates detections between frames so a card keeps its identity (and its cached identification) while it
/// moves or animates. Candidate pairs come from a spatial grid, are sorted by IoU (O(N log N)) and assigned greedily.
/// </summary>
public sealed class CardTracker
{
    private readonly List<Track> _tracks = new();
    private int _nextId = 1;

    /// <summary>Frames a card may be missing before its track (and overlay) is dropped. 0 = drop immediately.</summary>
    public int MaxMissedFrames { get; set; } = 0;
    public double MinIoU { get; set; } = 0.3;
    /// <summary>If a tracked card's fingerprint changes by more than this, the card was replaced: identify again.</summary>
    public int ContentChangedDistance { get; set; } = 14;

    public IReadOnlyList<Track> Tracks => _tracks;

    public void Reset() => _tracks.Clear();

    public IReadOnlyList<Track> Update(IReadOnlyList<(RectF Rect, CardFingerprint Fingerprint)> detections)
    {
        var grid = new SpatialGrid(cellSize: 128);
        for (int t = 0; t < _tracks.Count; t++) grid.Insert(_tracks[t].Rect, t);

        var pairs = new List<(double IoU, int Det, int Track)>();
        for (int d = 0; d < detections.Count; d++)
            foreach (int t in grid.Query(detections[d].Rect))
            {
                double iou = detections[d].Rect.IoU(_tracks[t].Rect);
                if (iou >= MinIoU) pairs.Add((iou, d, t));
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
            if (track.Fingerprint.Distance(fp) > ContentChangedDistance)
            {
                track.Identification = null;
                track.HasIdentification = false;
                track.DisplayRect = null;
            }
            track.Rect = rect;
            track.Fingerprint = fp;
            track.Missed = 0;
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
                survivors.Add(new Track { Id = _nextId++, Rect = detections[d].Rect, Fingerprint = detections[d].Fingerprint });

        _tracks.Clear();
        _tracks.AddRange(survivors);
        return _tracks;
    }
}
