using System.Windows.Threading;
using DraftOverlay.Core.Data;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.App;

/// <summary>
/// The running overlay: screen capture -> card pipeline on a low-priority background thread -> label window on the UI
/// thread. Dispose stops the thread (bounded wait) and closes the window, so nothing outlives it.
/// </summary>
internal sealed class OverlaySession : IDisposable
{
    private readonly OverlayPipeline _pipeline = new();
    private readonly OverlayWindow _window;
    private readonly CaptureLoop _loop;
    private readonly Dispatcher _ui;
    private bool _disposed;

    /// <summary>Named and unnamed ("?") cards now on screen. Raised on the UI thread when the counts change.</summary>
    public event Action<int, int>? CardsChanged;
    /// <summary>Raised on the UI thread when the capture fails for good.</summary>
    public event Action<Exception>? Failed;

    public int Named { get; private set; }
    public int Unknown { get; private set; }
    public bool HiddenFromCapture => _window.HiddenFromCapture;

    public OverlaySession(LoadedSet set, RatingsView ratings, Screen screen)
    {
        _ui = Dispatcher.CurrentDispatcher;
        _pipeline.Index = set.Index;
        _pipeline.Ratings = ratings;
        _window = new OverlayWindow(screen.Bounds);
        _window.Prepare(); // exclude it from capture before the first frame is taken
        _loop = new CaptureLoop(new ScreenCapture(screen.Bounds), _pipeline, items => _ui.BeginInvoke(() => Draw(items)));
        var recent = new Queue<DateTime>();
        _loop.Error += e =>
        {
            // One bad frame is not worth stopping for; a capture that keeps failing (20 times in a minute) is.
            var now = DateTime.UtcNow;
            recent.Enqueue(now);
            while (recent.Peek() < now.AddMinutes(-1)) recent.Dequeue();
            if (recent.Count == 20) _ui.BeginInvoke(() => { if (!_disposed) Failed?.Invoke(e); });
        };
        _loop.Start();
    }

    /// <summary>New ratings (deck colours changed): labels update on the next frame without re-identifying cards.</summary>
    public void Show(RatingsView ratings)
    {
        _pipeline.Ratings = ratings;
        _loop.Invalidate();
    }

    private void Draw(IReadOnlyList<OverlayItem> items)
    {
        if (_disposed) return;
        _window.Show(items);
        int named = items.Count(i => i.Status != CardStatus.Unidentified), unknown = items.Count - named;
        if ((named, unknown) == (Named, Unknown)) return;
        (Named, Unknown) = (named, unknown);
        CardsChanged?.Invoke(named, unknown);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // The loop's thread is joined (bounded) on a pool thread, so this never deadlocks on the UI thread.
        Task.Run(() => _loop.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(4));
        _window.Close();
    }
}
