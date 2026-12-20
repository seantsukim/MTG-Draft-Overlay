namespace DraftOverlay.Core.Tests;

/// <summary>Detection, identification and overlay behaviour on synthetic screens.</summary>
public class DetectionTests
{
    private static readonly CardIndex Index = TestImages.BuildIndex(count: 40);
    private static readonly RatingsView Ratings = TestImages.BuildRatings(count: 40);

    private static (OverlayPipeline Pipeline, Frame Frame) Setup(GrayImage screen)
    {
        var pipeline = TestImages.Pipeline(Index, Ratings);
        return (pipeline, new Frame(screen, 1, 0, 0));
    }

    private static void AssertCovers(RectF expected, RectF actual, double minIoU = 0.85) =>
        Assert.True(expected.IoU(actual) >= minIoU, $"Overlay {actual} does not match card {expected} (IoU {expected.IoU(actual):0.00}).");

    [Fact]
    public void EmptyScreen_ShowsNoOverlay()
    {
        var (pipeline, frame) = Setup(TestImages.Background(960, 540));
        Assert.Empty(pipeline.Process(frame));
    }

    [Fact]
    public void SingleCard_IsIdentified_WithGradeAndGihWinRate()
    {
        var screen = TestImages.Background(960, 540);
        var rect = TestImages.CardRect(300, 100, 300);
        TestImages.DrawMtgCard(screen, rect, seed: 7);
        var (pipeline, frame) = Setup(screen);

        var item = Assert.Single(pipeline.Process(frame));

        Assert.Equal(CardStatus.Rated, item.Status);
        Assert.Equal(TestImages.NameFor(7), item.CardName);
        var rating = Ratings.For(TestImages.NameFor(7))!.Rating;
        Assert.Equal(rating.Grade!.Value.ToDisplay(), item.Label);
        Assert.Equal($"{rating.GihWinRate!.Value * 100:0.0}%", item.SubLabel);
        Assert.Equal(rating.Grade.Value.ToColor(), item.Color);
        AssertCovers(rect, item.ScreenRect);
    }

    [Theory]
    [InlineData(40)]   // tiny (e.g. a deck list thumbnail at 1/2 scale)
    [InlineData(70)]
    [InlineData(150)]
    [InlineData(300)]
    [InlineData(520)]  // zoomed card preview
    public void CardIsIdentified_RegardlessOfSize(int height)
    {
        var screen = TestImages.Background(960, 540);
        var rect = TestImages.CardRect(100, 10, height);
        TestImages.DrawMtgCard(screen, rect, seed: 12);
        var (pipeline, frame) = Setup(screen);

        var item = Assert.Single(pipeline.Process(frame));

        Assert.Equal(TestImages.NameFor(12), item.CardName);
        AssertCovers(rect, item.ScreenRect);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(15)]
    public void EveryCardOnScreen_GetsItsOwnOverlay(int count)
    {
        // Draft pack layout: up to 15 cards in a grid.
        var screen = TestImages.Background(1280, 720);
        var expected = new Dictionary<string, RectF>();
        for (int i = 0; i < count; i++)
        {
            int col = i % 8, row = i / 8;
            var rect = TestImages.CardRect(20 + col * 155, 20 + row * 240, 200);
            int seed = 3 + i * 2;
            TestImages.DrawMtgCard(screen, rect, seed);
            expected[TestImages.NameFor(seed)] = rect;
        }
        var (pipeline, frame) = Setup(screen);

        var items = pipeline.Process(frame);

        Assert.Equal(count, items.Count);
        foreach (var item in items)
        {
            Assert.Equal(CardStatus.Rated, item.Status);
            Assert.True(expected.TryGetValue(item.CardName!, out var rect), $"Unexpected card {item.CardName}");
            AssertCovers(rect, item.ScreenRect);
        }
        Assert.Equal(count, items.Select(i => i.CardName).Distinct().Count());
    }

    [Fact]
    public void CardsFromOtherGames_AndPlayingCards_GetNoOverlay()
    {
        var screen = TestImages.Background(960, 540);
        TestImages.DrawOtherGameCard(screen, TestImages.CardRect(40, 60, 300), seed: 1);
        TestImages.DrawOtherGameCard(screen, TestImages.CardRect(300, 60, 200), seed: 2);
        TestImages.DrawPlayingCard(screen, TestImages.CardRect(500, 60, 300), seed: 3);
        TestImages.DrawPlayingCard(screen, TestImages.CardRect(750, 60, 180), seed: 4);
        var (pipeline, frame) = Setup(screen);

        Assert.Empty(pipeline.Process(frame));
    }

    [Fact]
    public void MixedScreen_OnlyMagicCardsAreAnnotated()
    {
        var screen = TestImages.Background(960, 540);
        var mtg = TestImages.CardRect(40, 60, 300);
        TestImages.DrawMtgCard(screen, mtg, seed: 5);
        TestImages.DrawOtherGameCard(screen, TestImages.CardRect(320, 60, 300), seed: 5);
        TestImages.DrawPlayingCard(screen, TestImages.CardRect(600, 60, 300), seed: 5);
        var (pipeline, frame) = Setup(screen);

        var item = Assert.Single(pipeline.Process(frame));
        Assert.Equal(TestImages.NameFor(5), item.CardName);
        AssertCovers(mtg, item.ScreenRect);
    }

    [Fact]
    public void MagicCardThatCannotBeIdentified_ShowsWarningIndicatorOnItsShape()
    {
        var screen = TestImages.Background(960, 540);
        var rect = TestImages.CardRect(300, 80, 320);
        TestImages.DrawMtgCard(screen, rect, seed: 999); // a Magic card that is not in the loaded set
        var (pipeline, frame) = Setup(screen);

        var item = Assert.Single(pipeline.Process(frame));

        Assert.Equal(CardStatus.Unidentified, item.Status);
        Assert.Null(item.CardName);
        Assert.Equal(Grades.Unidentified, item.Color);
        AssertCovers(rect, item.ScreenRect);
    }

    [Fact]
    public void WhenCardMoves_OverlayMovesWithIt_AndKeepsIdentity()
    {
        var pipeline = TestImages.Pipeline(Index, Ratings);
        OverlayItem? previous = null;
        for (int step = 0; step < 6; step++)
        {
            var screen = TestImages.Background(960, 540);
            var rect = TestImages.CardRect(100 + step * 25, 50 + step * 10, 250);
            TestImages.DrawMtgCard(screen, rect, seed: 9);

            var item = Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));

            AssertCovers(rect, item.ScreenRect);
            Assert.Equal(TestImages.NameFor(9), item.CardName);
            if (previous is not null) Assert.Equal(previous.TrackId, item.TrackId);
            previous = item;
        }
        Assert.Equal(1, pipeline.IdentifyCalls); // identified once, then served from the track cache while moving
    }

    [Fact]
    public void WhenCardsRefreshInPlace_OverlayShowsTheNewCard()
    {
        var pipeline = TestImages.Pipeline(Index, Ratings);
        var rect = TestImages.CardRect(200, 80, 300);
        foreach (var seed in new[] { 4, 17, 30 }) // next pack: different card in the same slot
        {
            var screen = TestImages.Background(960, 540);
            TestImages.DrawMtgCard(screen, rect, seed);
            var item = Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));
            Assert.Equal(TestImages.NameFor(seed), item.CardName);
        }
    }

    [Fact]
    public void WhenCardDisappears_OverlayDisappears()
    {
        var pipeline = TestImages.Pipeline(Index, Ratings);
        var screen = TestImages.Background(960, 540);
        TestImages.DrawMtgCard(screen, TestImages.CardRect(200, 80, 300), seed: 3);
        Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));

        Assert.Empty(pipeline.Process(new Frame(TestImages.Background(960, 540), 1, 0, 0)));
    }

    [Fact]
    public void OverlayRect_IsMappedFromCaptureScaleToScreenCoordinates()
    {
        // Capture was downscaled 2x from a monitor whose top-left is at (1920, 0).
        var screen = TestImages.Background(960, 540);
        var rect = TestImages.CardRect(100, 50, 300);
        TestImages.DrawMtgCard(screen, rect, seed: 2);
        var pipeline = TestImages.Pipeline(Index, Ratings);

        var item = Assert.Single(pipeline.Process(new Frame(screen, 2, 1920, 0)));

        AssertCovers(rect.Scale(2, 1920, 0), item.ScreenRect);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(300)]
    public void CardOnBlackBackground_WhereItsBorderIsInvisible_IsStillIdentifiedAndOutlinedFully(int height)
    {
        // The black border blends into the background, so only the inner frame edge is visible.
        var screen = new GrayImage(960, 540);
        Array.Fill(screen.Pixels, (byte)12);
        var rect = TestImages.CardRect(200, 40, height);
        TestImages.DrawMtgCard(screen, rect, seed: 21);
        var (pipeline, frame) = Setup(screen);

        var item = Assert.Single(pipeline.Process(frame));

        Assert.Equal(TestImages.NameFor(21), item.CardName);
        AssertCovers(rect, item.ScreenRect, minIoU: 0.88);
    }

    [Fact]
    public void NoSetLoaded_ShowsNothing()
    {
        var screen = TestImages.Background(960, 540);
        TestImages.DrawMtgCard(screen, TestImages.CardRect(100, 50, 300), seed: 2);
        Assert.Empty(new OverlayPipeline().Process(new Frame(screen, 1, 0, 0)));
    }

    [Fact]
    public void CardWithoutEnoughGames_IsShownAsNotAvailable()
    {
        var totals = TestImages.BuildTotals(40);
        var lowGames = new GameTotals(totals.Names);
        foreach (var (card, deck, copies, wins) in totals.EachCount())
            lowGames.AddInHand(deck, card, card == 0 ? 12 : copies, card == 0 ? 8 : wins); // card 0 = seed 1: only 12 games
        var pipeline = TestImages.Pipeline(Index, RatingsView.Build(lowGames, DeckColors.None));
        var screen = TestImages.Background(960, 540);
        TestImages.DrawMtgCard(screen, TestImages.CardRect(100, 50, 300), seed: 1);

        var item = Assert.Single(pipeline.Process(new Frame(screen, 1, 0, 0)));

        Assert.Equal(CardStatus.NoRatingData, item.Status);
        Assert.Equal("n/a", item.Label);
        Assert.Equal(Grades.NoData, item.Color);
    }

    [Fact]
    public void ChangingDeckColors_UpdatesLabelsOnTheNextFrame_WithoutReidentifying()
    {
        var totals = TestImages.BuildTotals(40);
        var pipeline = TestImages.Pipeline(Index, RatingsView.Build(totals, DeckColors.None));
        var screen = TestImages.Background(960, 540);
        TestImages.DrawMtgCard(screen, TestImages.CardRect(100, 50, 300), seed: 6);
        var frame = new Frame(screen, 1, 0, 0);

        var all = Assert.Single(pipeline.Process(frame));
        pipeline.Ratings = RatingsView.Build(totals, DeckColors.Black | DeckColors.Red);
        var br = Assert.Single(pipeline.Process(frame));

        Assert.Equal(all.TrackId, br.TrackId);
        Assert.Equal(1, pipeline.IdentifyCalls);
        var expected = RatingsView.Build(totals, DeckColors.Black | DeckColors.Red).For(TestImages.NameFor(6))!.Rating;
        Assert.Equal($"{expected.GihWinRate!.Value * 100:0.0}%", br.SubLabel);
        Assert.NotEqual(all.SubLabel, br.SubLabel);
    }

    [Fact]
    public void CardsJoinedByABadgeAcrossTheGap_AreStillFoundSeparately()
    {
        // MTG Arena puts a dark flip-arrow badge on the left border of double-faced cards. It reaches into the gap
        // and touches the neighbouring card, so the two outlines become one wide shape.
        var screen = TestImages.Background(960, 540);
        var left = TestImages.CardRect(100, 120, 240);
        var right = TestImages.CardRect(left.Right + 16, 120, 240);
        TestImages.DrawMtgCard(screen, left, seed: 3);
        TestImages.DrawMtgCard(screen, right, seed: 4);
        for (int y = 170; y < 205; y++)
            for (int x = (int)left.Right - 2; x < (int)right.X + 22; x++)
                screen[x, y] = (byte)((x - (int)left.Right + 2) % 34 < 2 || y is 170 or 204 ? 230 : 30);
        var (pipeline, frame) = Setup(screen);

        var items = pipeline.Process(frame);

        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.CardName == TestImages.NameFor(3) && i.ScreenRect.IoU(left) > 0.8);
        Assert.Contains(items, i => i.CardName == TestImages.NameFor(4) && i.ScreenRect.IoU(right) > 0.8);
    }
}
