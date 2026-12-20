using System.Net;
using System.Text.Json;

namespace DraftOverlay.Core.Tests;

public class RetryPolicyTests
{
    [Fact]
    public async Task RetriesTransientFailures_ThenSucceeds()
    {
        int calls = 0;
        var policy = FakeHttp.NoWaitRetry();
        var result = await policy.ExecuteAsync(_ =>
        {
            calls++;
            if (calls < 3) throw new HttpRequestException("network down");
            return Task.FromResult(42);
        });
        Assert.Equal(42, result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GivesUpAfterMaxAttempts()
    {
        int calls = 0;
        var policy = FakeHttp.NoWaitRetry(attempts: 4);
        await Assert.ThrowsAsync<TransientHttpException>(() => policy.ExecuteAsync<int>(_ =>
        {
            calls++;
            throw new TransientHttpException(HttpStatusCode.ServiceUnavailable, null, "503");
        }));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task DoesNotRetryPermanentErrors()
    {
        int calls = 0;
        var policy = FakeHttp.NoWaitRetry();
        await Assert.ThrowsAsync<HttpRequestException>(() => policy.ExecuteAsync<int>(_ =>
        {
            calls++;
            throw new HttpRequestException("not found", null, HttpStatusCode.NotFound);
        }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task StopsWhenCallerCancels()
    {
        using var cts = new CancellationTokenSource();
        var policy = new RetryPolicy { BaseDelay = TimeSpan.FromSeconds(30) };
        var task = policy.ExecuteAsync<int>(_ => throw new HttpRequestException("down"), cts.Token);
        cts.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task HonorsRetryAfter_AndBacksOffExponentially()
    {
        var delays = new List<TimeSpan>();
        var policy = new RetryPolicy
        {
            MaxAttempts = 4,
            BaseDelay = TimeSpan.FromMilliseconds(100),
            Delay = (d, _) => { delays.Add(d); return Task.CompletedTask; },
        };
        int calls = 0;
        await policy.ExecuteAsync(_ =>
        {
            calls++;
            return calls switch
            {
                1 => throw new TransientHttpException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(2), "429"),
                2 or 3 => throw new HttpRequestException("reset"),
                _ => Task.FromResult(1),
            };
        });
        Assert.Equal(TimeSpan.FromSeconds(2), delays[0]);
        Assert.InRange(delays[1].TotalMilliseconds, 160, 240); // 100 * 2^1 +-20%
        Assert.InRange(delays[2].TotalMilliseconds, 320, 480); // 100 * 2^2 +-20%
    }
}

public class SeventeenLandsClientTests
{
    private const string RatingsJson = """
        [
          {"name":"Llanowar Elves","color":"G","rarity":"common","ever_drawn_win_rate":0.573,"ever_drawn_game_count":41234,"url":"https://cards.scryfall.io/large/front/a/b/x.jpg"},
          {"name":"Fable of the Mirror-Breaker // Reflection of Kiki-Jiki","color":"R","rarity":"rare","ever_drawn_win_rate":0.621,"ever_drawn_game_count":3100},
          {"name":"Brand New Card","color":"U","rarity":"mythic","ever_drawn_win_rate":null,"ever_drawn_game_count":0},
          {"some_unknown_field":true}
        ]
        """;

    [Fact]
    public async Task ParsesRatings_Tolerantly()
    {
        var http = new FakeHttp().On("/card_ratings/data", FakeHttp.Json(RatingsJson));
        var client = new SeventeenLandsClient(new HttpClient(http), FakeHttp.NoWaitRetry());

        var ratings = await client.GetCardRatingsAsync("FDN", "PremierDraft");

        Assert.Equal(3, ratings.Count);
        Assert.Equal(0.573, ratings[0].GihWinRate);
        Assert.Equal(41234, ratings[0].GihGames);
        Assert.Equal("fable of the mirror-breaker", ratings[1].Key);
        Assert.Null(ratings[2].GihWinRate);
        Assert.Contains("expansion=FDN", http.Requests[0].Query);
        Assert.Contains("event_type=PremierDraft", http.Requests[0].Query);
    }

    [Fact]
    public async Task RetriesWhen17LandsFails()
    {
        var http = new FakeHttp().On("/card_ratings/data",
            FakeHttp.Status(HttpStatusCode.ServiceUnavailable),
            FakeHttp.Throws(),
            FakeHttp.Status(HttpStatusCode.TooManyRequests),
            FakeHttp.Json(RatingsJson));
        var client = new SeventeenLandsClient(new HttpClient(http), FakeHttp.NoWaitRetry());

        var ratings = await client.GetCardRatingsAsync("FDN");

        Assert.Equal(3, ratings.Count);
        Assert.Equal(4, http.CountFor("/card_ratings/data"));
    }

    [Fact]
    public async Task Expansions_AreUppercased()
    {
        var http = new FakeHttp().On("/data/expansions", FakeHttp.Json("""["fdn","DSK",""]"""));
        var client = new SeventeenLandsClient(new HttpClient(http), FakeHttp.NoWaitRetry());
        Assert.Equal(["FDN", "DSK"], await client.GetExpansionsAsync());
    }
}

public class ScryfallClientTests
{
    [Fact]
    public async Task FollowsPagination_AndUsesFrontFaceOfDoubleFacedCards()
    {
        var page1 = """
            {"has_more":true,"next_page":"https://api.scryfall.com/cards/search?page=2&q=set%3Atst",
             "data":[{"id":"1","name":"Alpha","set":"tst","image_uris":{"normal":"https://img/alpha.jpg"}}]}
            """;
        var page2 = """
            {"has_more":false,
             "data":[{"id":"2","name":"Front // Back","set":"tst","card_faces":[{"image_uris":{"normal":"https://img/front.jpg"}},{"image_uris":{"normal":"https://img/back.jpg"}}]}]}
            """;
        var http = new FakeHttp()
            .On("/cards/search?q=", FakeHttp.Json(page1))
            .On("/cards/search?page=2", FakeHttp.Status(HttpStatusCode.BadGateway), FakeHttp.Json(page2));
        var client = new ScryfallClient(new HttpClient(http), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero };

        var cards = await client.GetSetCardsAsync("TST");

        Assert.Equal(["Alpha", "Front // Back"], cards.Select(c => c.Name));
        Assert.Equal("https://img/front.jpg", cards[1].ImageUrl);
        Assert.Equal(2, http.CountFor("/cards/search?page=2")); // 502 was retried
    }

    [Fact]
    public async Task ImageDownload_IsRetried()
    {
        var http = new FakeHttp().On("/img/a.jpg", FakeHttp.Throws(), FakeHttp.Status(HttpStatusCode.InternalServerError), FakeHttp.Bytes([1, 2, 3]));
        var client = new ScryfallClient(new HttpClient(http), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero };

        Assert.Equal([1, 2, 3], await client.DownloadImageAsync("https://cards.scryfall.io/img/a.jpg"));
        Assert.Equal(3, http.CountFor("/img/a.jpg"));
    }

    [Fact]
    public async Task UnknownCardName_ReturnsNull()
    {
        var client = new ScryfallClient(new HttpClient(new FakeHttp()), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero };
        Assert.Null(await client.GetByNameAsync("No Such Card"));
    }
}

public class GradeCalculatorTests
{
    [Fact]
    public void GradesFollowWinRateOrder_AndSkipSmallSamples()
    {
        var ratings = Enumerable.Range(0, 50)
            .Select(i => new CardRating($"C{i}", "W", "common", 0.45 + i * 0.004, 1000))
            .Append(new CardRating("Rare", "W", "rare", 0.70, 10))
            .ToList();

        var graded = new GradeCalculator { MinGames = 200 }.Apply(ratings);

        Assert.Null(graded.Single(r => r.Name == "Rare").Grade);
        var ordered = graded.Where(r => r.Grade is not null).OrderBy(r => r.GihWinRate).Select(r => r.Grade!.Value).ToList();
        for (int i = 1; i < ordered.Count; i++) Assert.True(ordered[i] >= ordered[i - 1]);
        Assert.Equal(LetterGrade.F, ordered[0]);
        Assert.True(ordered[^1] >= LetterGrade.A);
    }

    [Fact]
    public void ZScoreBands()
    {
        var g = new GradeCalculator();
        Assert.Equal(LetterGrade.APlus, g.GradeFor(2.5));
        Assert.Equal(LetterGrade.BMinus, g.GradeFor(0.4));
        Assert.Equal(LetterGrade.CPlus, g.GradeFor(0.0));
        Assert.Equal(LetterGrade.F, g.GradeFor(-3));
    }

    [Fact]
    public void ColorsGetWarmerAsGradesDrop()
    {
        Assert.True(LetterGrade.APlus.ToColor().G > LetterGrade.APlus.ToColor().R); // green
        Assert.True(LetterGrade.F.ToColor().R > LetterGrade.F.ToColor().G);         // red
    }
}

public class CardDatabaseAndLoaderTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"overlay-test-{Guid.NewGuid():N}.db");
    private string Conn => $"Data Source={_dbPath};Pooling=False";

    public void Dispose()
    {
        try { File.Delete(_dbPath); } catch (IOException) { }
    }

    private static byte[] Encode(GrayImage img) =>
        [.. BitConverter.GetBytes(img.Width), .. BitConverter.GetBytes(img.Height), .. img.Pixels];

    private static GrayImage Decode(byte[] b) =>
        new(BitConverter.ToInt32(b, 0), BitConverter.ToInt32(b, 4), b[8..]);

    [Fact]
    public void RatingsAndFingerprints_RoundTrip()
    {
        var db = new CardDatabase(Conn);
        var fetched = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        db.SaveRatings("TST", "PremierDraft", [new CardRating("A", "W", "common", 0.55, 100), new CardRating("B", "U", "rare", null, 0)], fetched);
        var fp = CardFingerprint.Compute(TestImages.ReferenceImage(3));
        db.SaveFingerprint("TST", new StoredFingerprint("A", "id-a", "https://img/a", fp));

        var (ratings, when) = db.LoadRatings("TST", "PremierDraft");
        var fps = db.LoadFingerprints("TST");

        Assert.Equal(fetched, when);
        Assert.Equal(2, ratings.Count);
        Assert.Null(ratings.Single(r => r.Name == "B").GihWinRate);
        var loaded = fps["a"].Fingerprint;
        Assert.Equal(fp.FullHash, loaded.FullHash);
        Assert.Equal(fp.ArtHash, loaded.ArtHash);
        Assert.Equal(fp.Border, loaded.Border);
        Assert.Equal(fp.Layout, loaded.Layout);
    }

    private static string RatingsJson(int n) => JsonSerializer.Serialize(Enumerable.Range(1, n).Select(i => new
    {
        name = TestImages.NameFor(i), color = "W", rarity = "common",
        ever_drawn_win_rate = 0.5 + i * 0.005, ever_drawn_game_count = 1000,
    }));

    private static string ScryfallJson(int n) => JsonSerializer.Serialize(new
    {
        has_more = false,
        data = Enumerable.Range(1, n).Select(i => new
        {
            id = $"id{i}", name = TestImages.NameFor(i), set = "tst",
            image_uris = new { normal = $"https://cards.scryfall.io/normal/{i}.jpg" },
        }),
    });

    private FakeHttp SiteWith(int n, bool flakyImages, int brokenImage = -1)
    {
        var http = new FakeHttp()
            .On("/card_ratings/data", FakeHttp.Status(HttpStatusCode.BadGateway), FakeHttp.Json(RatingsJson(n)))
            .On("/cards/search", FakeHttp.Throws(), FakeHttp.Json(ScryfallJson(n)));
        for (int i = 1; i <= n; i++)
        {
            var bytes = Encode(TestImages.ReferenceImage(i));
            if (i == brokenImage) http.On($"/normal/{i}.jpg", FakeHttp.Status(HttpStatusCode.ServiceUnavailable));
            else if (flakyImages) http.On($"/normal/{i}.jpg", FakeHttp.Status(HttpStatusCode.ServiceUnavailable), FakeHttp.Bytes(bytes));
            else http.On($"/normal/{i}.jpg", FakeHttp.Bytes(bytes));
        }
        return http;
    }

    private SetLoader Loader(FakeHttp http) => new(
        new SeventeenLandsClient(new HttpClient(http), FakeHttp.NoWaitRetry()),
        new ScryfallClient(new HttpClient(http), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero },
        new CardDatabase(Conn), Decode);

    [Fact]
    public async Task LoadsSet_RetryingFlakyEndpoints_AndCachesImages()
    {
        var http = SiteWith(6, flakyImages: true);

        var result = await Loader(http).LoadAsync("tst", "PremierDraft");

        Assert.Equal("TST", result.Index.SetCode);
        Assert.Equal(6, result.ReferenceCards);
        Assert.Equal(6, result.RatedCards);
        Assert.Empty(result.Warnings);
        Assert.Equal(2, http.CountFor("/normal/1.jpg")); // 503 then success

        // Second load: ratings are fresh and every image is cached -> no image downloads at all.
        var http2 = SiteWith(6, flakyImages: false);
        var again = await Loader(http2).LoadAsync("TST", "PremierDraft");
        Assert.Equal(6, again.ReferenceCards);
        Assert.Equal(0, http2.CountFor("/normal/"));
        Assert.Equal(0, http2.CountFor("/card_ratings/data"));
    }

    [Fact]
    public async Task WhenSitesAreDown_FallsBackToCache()
    {
        await Loader(SiteWith(4, flakyImages: false)).LoadAsync("TST", "PremierDraft");
        var down = new FakeHttp().On("/", FakeHttp.Status(HttpStatusCode.ServiceUnavailable));
        var loader = new SetLoader(
            new SeventeenLandsClient(new HttpClient(down), FakeHttp.NoWaitRetry(3)),
            new ScryfallClient(new HttpClient(down), FakeHttp.NoWaitRetry(3)) { MinSpacing = TimeSpan.Zero },
            new CardDatabase(Conn), Decode) { RatingsMaxAge = TimeSpan.Zero }; // force a refresh attempt

        var result = await loader.LoadAsync("TST", "PremierDraft");

        Assert.Equal(4, result.ReferenceCards);
        Assert.Contains(result.Warnings, w => w.Contains("17Lands unreachable"));
        Assert.Contains(result.Warnings, w => w.Contains("Scryfall set list failed"));
    }

    [Theory]
    [InlineData("https://cards.17landscapes.com/display/front/8/d/8d8432a7-1c8a-4cfb-947c-ecf9791063eb.webp?1783909131",
                "https://cards.scryfall.io/normal/front/8/d/8d8432a7-1c8a-4cfb-947c-ecf9791063eb.jpg")]
    [InlineData("https://example.com/other.webp", null)]
    [InlineData("https://example.com/card.jpg", "https://example.com/card.jpg")]
    [InlineData(null, null)]
    public void SeventeenLandsImageLinks_AreRewrittenToScryfallJpegs(string? input, string? expected) =>
        Assert.Equal(expected, SetLoader.ToScryfallImageUrl(input));

    [Fact]
    public async Task OneBrokenImage_DoesNotFailTheWholeSet()
    {
        var http = SiteWith(5, flakyImages: false, brokenImage: 3);
        var result = await Loader(http).LoadAsync("TST", "PremierDraft");
        Assert.Equal(4, result.ReferenceCards);
        Assert.Contains(result.Warnings, w => w.Contains(TestImages.NameFor(3)));
    }
}
