using System.Diagnostics;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Pipeline;

/// <summary>Supplies screen frames. The Windows app implements this with GDI screen capture.</summary>
public interface IFrameSource : IDisposable
{
    Frame? Capture();
}

public sealed class CaptureLoopOptions
{
    /// <summary>Time between captures. 250 ms (4 fps) keeps CPU use low while still tracking moving cards.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromMilliseconds(250);
    /// <summary>Mean absolute thumbnail difference (0-255) below which a frame counts as unchanged and is skipped.</summary>
    public double ChangeThreshold { get; set; } = 0.4;
    /// <summary>Even an unchanged screen is re-analysed this often, so a slow fade-in is never missed for long.</summary>
    public TimeSpan ForceRefresh { get; set; } = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Runs capture -> pipeline -> overlay on one low-priority background thread. Unchanged frames are skipped, so an idle
/// screen costs only a capture and a 64x36 thumbnail comparison. The thread is a background thread and
/// <see cref="StopAsync"/> joins it, so closing the app never leaves a process running.
/// </summary>
public sealed class CaptureLoop : IAsyncDisposable
{
    private readonly IFrameSource _source;
    private readonly OverlayPipeline _pipeline;
    private readonly Action<IReadOnlyList<OverlayItem>> _sink;
    private readonly CaptureLoopOptions _o;
    private readonly FrameChangeDetector _change;
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private IReadOnlyList<OverlayItem> _last = [];

    public CaptureLoop(IFrameSource source, OverlayPipeline pipeline, Action<IReadOnlyList<OverlayItem>> sink,
        CaptureLoopOptions? options = null)
    {
        _source = source;
        _pipeline = pipeline;
        _sink = sink;
        _o = options ?? new CaptureLoopOptions();
        _change = new FrameChangeDetector(_o.ChangeThreshold);
    }

    public bool IsRunning => _thread is { IsAlive: true };
    public int ProcessedFrames { get; private set; }
    public int SkippedFrames { get; private set; }
    public event Action<Exception>? Error;

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _thread = new Thread(() => Run(token))
        {
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
            Name = "DraftOverlay capture",
        };
        _thread.Start();
    }

    public async Task StopAsync(TimeSpan? timeout = null)
    {
        var thread = _thread;
        _cts?.Cancel();
        if (thread is not null)
            await Task.Run(() => thread.Join(timeout ?? TimeSpan.FromSeconds(3))).ConfigureAwait(false);
        _thread = null;
        _cts?.Dispose();
        _cts = null;
        _change.Reset();
        Publish([]); // never leave stale badges on screen
    }

    /// <summary>Forces the next frame to be analysed even if the screen did not change (e.g. after switching sets).</summary>
    public void Invalidate() => _change.Reset();

    private void Run(CancellationToken token)
    {
        var sw = new Stopwatch();
        var sinceProcessed = Stopwatch.StartNew();
        int consecutiveErrors = 0;
        while (!token.IsCancellationRequested)
        {
            sw.Restart();
            try
            {
                var frame = _source.Capture();
                if (frame is null)
                {
                    Publish([]);
                }
                else if (_change.HasChanged(frame.Image) || sinceProcessed.Elapsed >= _o.ForceRefresh)
                {
                    Publish(_pipeline.Process(frame));
                    ProcessedFrames++;
                    sinceProcessed.Restart();
                }
                else
                {
                    SkippedFrames++;
                }
                consecutiveErrors = 0;
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                Error?.Invoke(ex);
            }
            // Back off after repeated failures instead of spinning.
            var interval = _o.Interval * Math.Min(1 << Math.Min(consecutiveErrors, 4), 16);
            var remaining = interval - sw.Elapsed;
            if (remaining < TimeSpan.FromMilliseconds(15)) remaining = TimeSpan.FromMilliseconds(15);
            token.WaitHandle.WaitOne(remaining);
        }
    }

    private void Publish(IReadOnlyList<OverlayItem> items)
    {
        if (items.SequenceEqual(_last)) return;
        _last = items;
        _sink(items);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _source.Dispose();
    }
}

/// <summary>Cheap "did the screen change?" test on a 64x36 thumbnail: O(P) once, O(1) memory.</summary>
public sealed class FrameChangeDetector(double threshold)
{
    private const int TW = 64, TH = 36;
    private byte[]? _previous;

    public void Reset() => _previous = null;

    public bool HasChanged(GrayImage image)
    {
        var thumb = image.Sample(new RectF(0, 0, image.Width, image.Height), TW, TH).Pixels;
        var prev = _previous;
        _previous = thumb;
        if (prev is null) return true;
        long diff = 0;
        for (int i = 0; i < thumb.Length; i++) diff += Math.Abs(thumb[i] - prev[i]);
        return (double)diff / thumb.Length > threshold;
    }
}
