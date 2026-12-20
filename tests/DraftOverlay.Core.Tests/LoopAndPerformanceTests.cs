using System.Diagnostics;

namespace DraftOverlay.Core.Tests;

public class CaptureLoopTests
{
    private sealed class ScriptedSource(Func<int, GrayImage?> frames) : IFrameSource
    {
        public int Captures;
        public bool Disposed;
        public Frame? Capture()
        {
            var img = frames(Interlocked.Increment(ref Captures));
            return img is null ? null : new Frame(img, 1, 0, 0);
        }
        public void Dispose() => Disposed = true;
    }

    private static readonly CardIndex Index = TestImages.BuildIndex(10);
    private static readonly RatingsView Ratings = TestImages.BuildRatings(10);
    private static readonly CaptureLoopOptions Fast = new() { Interval = TimeSpan.FromMilliseconds(20), ForceRefresh = TimeSpan.FromHours(1) };

    [Fact]
    public async Task StartsAndStopsCleanly_LeavingNoThreadBehind()
    {
        var source = new ScriptedSource(_ => TestImages.Background(320, 180, noisy: false));
        var loop = new CaptureLoop(source, TestImages.Pipeline(Index, Ratings), _ => { }, Fast);

        loop.Start();
        await Task.Delay(150);
        Assert.True(loop.IsRunning);

        var sw = Stopwatch.StartNew();
        await loop.DisposeAsync();
        Assert.False(loop.IsRunning);
        Assert.True(source.Disposed);
        Assert.True(sw.ElapsedMilliseconds < 2000, $"Stopping took {sw.ElapsedMilliseconds} ms");

        int after = source.Captures;
        await Task.Delay(100);
        Assert.Equal(after, source.Captures); // really stopped
    }

    [Fact]
    public async Task CanBeRestartedAfterStopping()
    {
        var source = new ScriptedSource(_ => TestImages.Background(320, 180, noisy: false));
        var loop = new CaptureLoop(source, TestImages.Pipeline(Index, Ratings), _ => { }, Fast);
        for (int i = 0; i < 3; i++)
        {
            loop.Start();
            await Task.Delay(60);
            await loop.StopAsync();
            Assert.False(loop.IsRunning);
        }
    }

    [Fact]
    public async Task UnchangedScreen_IsNotReprocessed()
    {
        var still = TestImages.Background(320, 180, noisy: false);
        var source = new ScriptedSource(_ => still);
        await using var loop = new CaptureLoop(source, TestImages.Pipeline(Index, Ratings), _ => { }, Fast);

        loop.Start();
        await Task.Delay(400);
        await loop.StopAsync();

        Assert.Equal(1, loop.ProcessedFrames);
        Assert.True(loop.SkippedFrames >= 3);
    }

    [Fact]
    public async Task PublishesOverlays_WhenCardsAppear_AndClearsThemWhenTheyLeave()
    {
        var withCard = TestImages.Background(640, 360, noisy: false);
        TestImages.DrawMtgCard(withCard, TestImages.CardRect(100, 30, 250), seed: 4);
        var empty = TestImages.Background(640, 360, noisy: false);
        var source = new ScriptedSource(n => n is >= 3 and <= 6 ? withCard : empty);
        var published = new List<IReadOnlyList<OverlayItem>>();
        await using var loop = new CaptureLoop(source, TestImages.Pipeline(Index, Ratings),
            items => { lock (published) published.Add(items); }, Fast);

        loop.Start();
        await Task.Delay(400);
        await loop.StopAsync();

        lock (published)
        {
            Assert.Contains(published, p => p.Count == 1 && p[0].CardName == TestImages.NameFor(4));
            Assert.Empty(published[^1]); // card left -> overlay removed
        }
    }

    [Fact]
    public async Task KeepsRunning_WhenCaptureThrows()
    {
        var source = new ScriptedSource(n => n % 2 == 0 ? throw new InvalidOperationException("capture failed") : TestImages.Background(160, 90, noisy: false));
        int errors = 0;
        await using var loop = new CaptureLoop(source, TestImages.Pipeline(Index, Ratings), _ => { },
            new CaptureLoopOptions { Interval = TimeSpan.FromMilliseconds(5) });
        loop.Error += _ => Interlocked.Increment(ref errors);

        loop.Start();
        await Task.Delay(300);
        Assert.True(loop.IsRunning);
        await loop.StopAsync();
        Assert.True(errors > 0);
    }
}

public class PerformanceTests
{
    [Fact]
    public void BkTree_FindsSameNearestNeighbourAsBruteForce()
    {
        var rng = new Random(1);
        var items = Enumerable.Range(0, 2000).Select(_ => (ulong)rng.NextInt64()).ToList();
        int Metric(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);
        var tree = new BkTree<ulong>(Metric);
        foreach (var i in items) tree.Add(i);

        for (int q = 0; q < 200; q++)
        {
            var target = items[rng.Next(items.Count)] ^ (1UL << rng.Next(64)) ^ (1UL << rng.Next(64));
            var brute = items.Min(i => Metric(target, i));
            var (_, d, found) = tree.FindNearest(target, 10);
            Assert.True(found);
            Assert.Equal(brute, d);
        }
    }

    [Fact]
    public void FullHdFrameWithFifteenCards_ProcessesQuickly()
    {
        // 1920x1080 captured at half resolution, as the app does by default.
        var index = TestImages.BuildIndex(250); // a full set of references
        var screen = TestImages.Background(960, 540);
        for (int i = 0; i < 15; i++)
            TestImages.DrawMtgCard(screen, TestImages.CardRect(15 + i % 8 * 115, 15 + i / 8 * 230, 150), seed: 1 + i * 13);
        var pipeline = TestImages.Pipeline(index, TestImages.BuildRatings(250));
        var frame = new Frame(screen, 2, 0, 0);
        Assert.Equal(15, pipeline.Process(frame).Count); // warm-up + correctness

        var sw = Stopwatch.StartNew();
        const int runs = 10;
        for (int i = 0; i < runs; i++)
        {
            pipeline.Index = index; // drop the identification cache to measure the worst case
            pipeline.Process(frame);
        }
        double ms = sw.Elapsed.TotalMilliseconds / runs;
        // At 4 fps there are 250 ms per frame; staying far below that keeps CPU use low (~10% of one core or less).
        Assert.True(ms < 60, $"Average frame took {ms:0.0} ms");
    }

    [Fact]
    public void WorkGrowsRoughlyLinearlyWithCardCount()
    {
        var index = TestImages.BuildIndex(60);
        double TimeFor(int cards)
        {
            var screen = TestImages.Background(1280, 720);
            for (int i = 0; i < cards; i++)
                TestImages.DrawMtgCard(screen, TestImages.CardRect(10 + i % 16 * 78, 10 + i / 16 * 150, 105), seed: 1 + i % 60);
            var pipeline = TestImages.Pipeline(index, TestImages.BuildRatings(60));
            var frame = new Frame(screen, 1, 0, 0);
            pipeline.Process(frame);
            var sw = Stopwatch.StartNew();
            for (int r = 0; r < 5; r++) { pipeline.Index = index; pipeline.Process(frame); }
            return sw.Elapsed.TotalMilliseconds;
        }
        double t8 = TimeFor(8), t64 = TimeFor(64);
        // 8x the cards must cost far less than 8x^2 = 64x the time (quadratic). Allow generous noise.
        Assert.True(t64 < t8 * 20, $"8 cards: {t8:0.0} ms, 64 cards: {t64:0.0} ms");
    }
}
