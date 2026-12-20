using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;
using DraftOverlay.Core.Pipeline;

namespace DraftOverlay.Core.Tests;

/// <summary>Labels must stay put: no blinking when detection misses a frame, no jitter, and no lingering when the card goes.</summary>
public class StabilityTests
{
    private static readonly CardIndex Index = TestImages.BuildIndex(count: 20);

    private static (GrayImage Screen, RectF Card) Screen(int seed = 5)
    {
        var screen = TestImages.Background(960, 540);
        var card = TestImages.CardRect(300, 100, 280);
        TestImages.DrawMtgCard(screen, card, seed);
        return (screen, card);
    }

    /// <summary>A pipeline whose detector returns whatever the test says for each frame.</summary>
    private static (OverlayPipeline Pipeline, Func<IReadOnlyList<RectF>> Real, Action<Func<GrayImage, IReadOnlyList<RectF>>> Use) Rig()
    {
        var real = new CardDetector();
        Func<GrayImage, IReadOnlyList<RectF>> current = real.Detect;
        var pipeline = new OverlayPipeline(img => current(img)) { Index = Index, Ratings = TestImages.BuildRatings(20) };
        return (pipeline, () => [], f => current = f);
    }

    [Fact]
    public void CardMissedByDetectionForAFewFrames_KeepsItsLabelInPlace()
    {
        var (screen, card) = Screen();
        var (pipeline, _, use) = Rig();
        var frame = new Frame(screen, 1, 0, 0);
        var first = Assert.Single(pipeline.Process(frame));
        Assert.Equal(TestImages.NameFor(5), first.CardName);

        use(_ => []); // detection glitches: nothing found for several frames
        for (int i = 0; i < 6; i++)
        {
            var held = Assert.Single(pipeline.Process(frame));
            Assert.Equal(first.TrackId, held.TrackId);
            Assert.Equal(first.ScreenRect, held.ScreenRect);
            Assert.Equal(first.Label, held.Label);
        }
    }

    [Fact]
    public void CardThatLeavesTheScreen_LosesItsLabelAtOnce_EvenThoughMissesAreTolerated()
    {
        var (screen, _) = Screen();
        var (pipeline, _, use) = Rig();
        Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));

        use(_ => []);
        var empty = TestImages.Background(960, 540);
        Assert.Empty(pipeline.Process(new Frame(empty, 1, 0, 0)));
    }

    [Fact]
    public void CardReplacedInTheSameSlot_WhileUndetected_DoesNotKeepTheOldLabel()
    {
        var (screen, card) = Screen(seed: 5);
        var (pipeline, _, use) = Rig();
        Assert.Equal(TestImages.NameFor(5), Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0))).CardName);

        use(_ => []);
        var (other, _) = Screen(seed: 9);
        Assert.DoesNotContain(pipeline.Process(new Frame(other, 1, 0, 0)), i => i.CardName == TestImages.NameFor(5));
    }

    [Fact]
    public void SmallBoxWobbles_DoNotMoveTheOutline()
    {
        var (screen, card) = Screen();
        var (pipeline, _, use) = Rig();
        var frame = new Frame(screen, 1, 0, 0);
        use(_ => [card]);
        var first = Assert.Single(pipeline.Process(frame));
        foreach (var (dx, dy, dw) in new[] { (1, 0, 0), (-2, 1, 2), (0, -1, -1), (2, 2, 1) })
        {
            use(_ => [new RectF(card.X + dx, card.Y + dy, card.Width + dw, card.Height + dw)]);
            Assert.Equal(first.ScreenRect, Assert.Single(pipeline.Process(frame)).ScreenRect);
        }
    }

    [Fact]
    public void CardMovedFarEnough_OutlineFollowsIt()
    {
        var (screen, card) = Screen();
        var (pipeline, _, use) = Rig();
        var first = Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));

        var moved = TestImages.Background(960, 540);
        var to = card with { X = card.X + 60 };
        TestImages.DrawMtgCard(moved, to, seed: 5);
        var after = Assert.Single(pipeline.Process(new Frame(moved, 1, 0, 0)));
        Assert.Equal(first.CardName, after.CardName);
        Assert.True(after.ScreenRect.IoU(to) > 0.85);
    }

    [Fact]
    public void ShapeThatFailedOnItsFirstFrame_IsTriedAgain()
    {
        var (screen, card) = Screen();
        var (pipeline, _, use) = Rig();
        var frame = new Frame(screen, 1, 0, 0);
        // First frame: a badly placed box (e.g. a glow merged with the card) that cannot be identified.
        use(_ => [new RectF(card.X - card.Width * 0.3f, card.Y, card.Width, card.Height)]);
        Assert.DoesNotContain(pipeline.Process(frame), i => i.CardName is not null);

        use(new CardDetector().Detect); // later frames: the box is right
        var named = Enumerable.Range(0, 8).Select(_ => pipeline.Process(frame)).Any(items => items.Any(i => i.CardName == TestImages.NameFor(5)));
        Assert.True(named, "The card was never identified after its first bad frame");
    }
}
