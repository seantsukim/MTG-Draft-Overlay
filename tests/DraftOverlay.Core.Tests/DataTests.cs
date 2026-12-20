using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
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

/// <summary>Builds small 17Lands-format game files.</summary>
internal static class GameFiles
{
    public sealed record Game(string Colors, bool Won, Dictionary<string, (int Hand, int Drawn)> Cards);

    /// <summary>CSV text in the public dataset layout, including a quoted field with a comma and Windows line ends.</summary>
    public static string Csv(IReadOnlyList<string> cards, IEnumerable<Game> games, string newline = "\r\n")
    {
        var sb = new StringBuilder();
        sb.Append("expansion,event_type,draft_id,rank,main_colors,splash_colors,won");
        foreach (var c in cards) sb.Append($",deck_{c},opening_hand_{c},drawn_{c}");
        sb.Append(newline);
        foreach (var g in games)
        {
            sb.Append($"TST,PremierDraft,abc,\"gold, 2\",{g.Colors},,{(g.Won ? "True" : "False")}");
            foreach (var c in cards)
            {
                var (hand, drawn) = g.Cards.GetValueOrDefault(c);
                sb.Append($",2,{hand},{drawn}");
            }
            sb.Append(newline);
        }
        return sb.ToString();
    }

    public static byte[] Gzip(string text)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest)) gz.Write(Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }

    /// <summary>
    /// Cards "Test Card 1..n" (plus a basic Plains) in many games. Card i is in hand in white-blue games and wins
    /// those more often the higher i is; in black-red games the order is reversed.
    /// </summary>
    public static (List<string> Cards, string Csv) Set(int n, int gamesPerCard = 1200)
    {
        var cards = Enumerable.Range(1, n).Select(TestImages.NameFor).Append("Plains").ToList();
        var games = new List<Game>();
        for (int i = 1; i <= n; i++)
            for (int g = 0; g < gamesPerCard; g++)
            {
                bool wu = g % 2 == 0;
                int threshold = wu ? 400 + i * 10 : 600 - i * 10;
                games.Add(new Game(wu ? "WU" : "BR", g * 1000 / gamesPerCard < threshold,
                    new() { [TestImages.NameFor(i)] = (g % 3 == 0 ? 1 : 0, g % 3 == 0 ? 0 : 1), ["Plains"] = (3, 2) }));
            }
        return (cards, Csv(cards, games));
    }

    /// <summary>A body stream that fails after <paramref name="failAfter"/> bytes, like a dropped connection.</summary>
    public sealed class BreakingStream(byte[] data, int failAfter) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Position >= failAfter) throw new IOException("connection reset");
            return base.Read(buffer, offset, (int)Math.Min(count, failAfter - Position));
        }
        public override int Read(Span<byte> buffer)
        {
            if (Position >= failAfter) throw new IOException("connection reset");
            return base.Read(buffer[..(int)Math.Min(buffer.Length, failAfter - Position)]);
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => new(Read(buffer.Span));
    }

    /// <summary>Serves a file like S3: HEAD with ETag, GET with Range support.</summary>
    public static Func<HttpRequestMessage, HttpResponseMessage> Serve(byte[] file, string etag, int breakFirstGetAfter = -1)
    {
        bool broken = breakFirstGetAfter < 0;
        return req =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK);
            resp.Headers.ETag = new EntityTagHeaderValue(etag);
            if (req.Method == HttpMethod.Head)
            {
                resp.Content = new ByteArrayContent([]);
                resp.Content.Headers.ContentLength = file.Length;
                resp.Content.Headers.LastModified = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
                return resp;
            }
            long from = req.Headers.Range?.Ranges.First().From ?? 0;
            var rest = file[(int)from..];
            if (!broken)
            {
                broken = true;
                resp.Content = new StreamContent(new BreakingStream(rest, breakFirstGetAfter));
                resp.Content.Headers.ContentLength = rest.Length;
                return resp;
            }
            resp.Content = new ByteArrayContent(rest);
            if (from > 0)
            {
                resp.StatusCode = HttpStatusCode.PartialContent;
                resp.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, file.Length - 1, file.Length);
            }
            return resp;
        };
    }
}

public class GameDataTests
{
    [Fact]
    public void Aggregator_CountsEveryCopyInHand_ByDeckColors()
    {
        var cards = new List<string> { "Alpha", "Beta" };
        var csv = GameFiles.Csv(cards,
        [
            new("WU", true, new() { ["Alpha"] = (1, 1) }),            // 2 copies in hand, won
            new("WU", false, new() { ["Alpha"] = (0, 1), ["Beta"] = (1, 0) }),
            new("B", true, new() { ["Beta"] = (0, 2) }),
            new("BRG", false, new()),
        ], newline: "\n");

        var totals = GameDataAggregator.Aggregate(new MemoryStream(Encoding.UTF8.GetBytes(csv.TrimEnd('\n')))); // no final newline

        Assert.Equal(["Alpha", "Beta"], totals.Names);
        Assert.Equal(4, totals.TotalGames);
        Assert.Equal((2L, 1L), totals.Record(DeckColors.White | DeckColors.Blue));
        var all = totals.Ratings(DeckColors.None, new GradeCalculator { MinGames = 1 });
        Assert.Equal(3, all[0].GihGames); // 2 + 1 copies
        Assert.Equal(2, all[0].GihWins);
        Assert.Equal(3, all[1].GihGames);
        Assert.Equal(2, all[1].GihWins);
        var black = totals.Ratings(DeckColors.Black, new GradeCalculator { MinGames = 1 }); // every deck with black: B and BRG
        Assert.Equal(0, black[0].GihGames);
        Assert.Equal(2, black[1].GihGames);
        Assert.Equal((2L, 1L), totals.Record(DeckColors.Black));
    }

    [Fact]
    public void Aggregator_RejectsFilesWithoutGameColumns() =>
        Assert.Throws<InvalidDataException>(() => GameDataAggregator.Aggregate(new MemoryStream("a,b,c\n1,2,3\n"u8.ToArray())));

    [Fact]
    public void DeckColorChoice_OneColorMeansAnyDeckWithIt_TwoMeansExactly()
    {
        var wu = DeckColors.White | DeckColors.Blue;
        Assert.True(DeckColors.None.Includes(DeckColors.Black));
        Assert.True(DeckColors.Blue.Includes(wu));
        Assert.True(DeckColors.Blue.Includes(DeckColors.Blue | DeckColors.Black | DeckColors.Green));
        Assert.False(DeckColors.Blue.Includes(DeckColors.Red));
        Assert.True(wu.Includes(wu));
        Assert.False(wu.Includes(wu | DeckColors.Red));
        Assert.Equal("White-blue decks", wu.Describe());
        Assert.Equal(DeckColors.Black | DeckColors.Green, DeckColorsExtensions.Parse("BG"));
    }

    [Fact]
    public void RatingsView_FallsBackToAllDecks_WhenAColorChoiceHasTooFewGames()
    {
        var totals = TestImages.BuildTotals(20);
        var green = RatingsView.Build(totals, DeckColors.Green); // nobody played green
        Assert.True(green.TooFewGames);
        Assert.All(green.All, r => Assert.True(r.FromAllDecks));

        var wu = RatingsView.Build(totals, DeckColors.White | DeckColors.Blue);
        Assert.False(wu.TooFewGames);
        Assert.All(wu.All, r => Assert.False(r.FromAllDecks));
        Assert.Equal(50_000, wu.Games);
    }
}

public class GradeCalculatorTests
{
    private static CardRating Card(string name, double wr, long games = 10_000) => new(name, games, (long)Math.Round(wr * games));

    [Fact]
    public void AverageCardIsAC_AndEachThirdOfAStandardDeviationIsOneStep()
    {
        // Win rates 0.50 and 0.60 repeated: mean 0.55, population SD 0.05.
        var cards = Enumerable.Range(0, 10).Select(i => Card($"c{i}", i % 2 == 0 ? 0.50 : 0.60)).ToList();
        cards.Add(Card("avg", 0.55));
        cards.Add(Card("plus1", 0.55 + 0.05 * 0.33));
        cards.Add(Card("minus2", 0.55 - 0.05 * 0.66));
        cards.Add(Card("top", 0.70));
        cards.Add(Card("bottom", 0.30));
        var g = new GradeCalculator();
        var graded = g.Apply(cards).ToDictionary(c => c.Name);
        // Recompute expected mean/sd over all rated cards to pick exact expectations.
        var rates = graded.Values.Select(c => (double)c.GihWins / c.GihGames).ToList();
        double mean = rates.Average(), sd = Math.Sqrt(rates.Average(r => (r - mean) * (r - mean)));
        foreach (var c in graded.Values) Assert.Equal(g.GradeFor((double)c.GihWins / c.GihGames, mean, sd), c.Grade);
        Assert.Equal(LetterGrade.C, g.GradeFor(mean, mean, sd));
        Assert.Equal(LetterGrade.CPlus, g.GradeFor(mean + 0.33 * sd, mean, sd));
        Assert.Equal(LetterGrade.CMinus, g.GradeFor(mean - 0.33 * sd, mean, sd));
        Assert.Equal(LetterGrade.BMinus, g.GradeFor(mean + 0.66 * sd, mean, sd));
        Assert.True(graded["top"].Grade >= LetterGrade.A); // the outliers widen the spread, so not necessarily A+
        Assert.True(graded["bottom"].Grade <= LetterGrade.DMinus);
    }

    [Fact]
    public void CardsUnder500Games_AndBasicLands_AreNotRated()
    {
        var graded = new GradeCalculator().Apply([Card("A", 0.55), Card("B", 0.58), Card("Rare", 0.65, 499), Card("Island", 0.56),
            Card("Snow-Covered Forest", 0.56)]);
        Assert.Null(graded.Single(c => c.Name == "Rare").Grade);
        Assert.Null(graded.Single(c => c.Name == "Rare").GihWinRate);
        Assert.Null(graded.Single(c => c.Name == "Island").Grade);
        Assert.Null(graded.Single(c => c.Name == "Snow-Covered Forest").Grade);
        Assert.NotNull(graded.Single(c => c.Name == "A").Grade);
    }

    [Fact]
    public void NameKeys_JoinSeventeenLandsAndScryfallNames()
    {
        Assert.Equal(CardRating.NameKey("Fable of the Mirror-Breaker // Reflection of Kiki-Jiki"), CardRating.NameKey("Fable of the Mirror-Breaker"));
        Assert.Equal(CardRating.NameKey("Lim-Dûl's Vault"), CardRating.NameKey("Lim-Dul's Vault"));
    }

    [Fact]
    public void ColorsGetWarmerAsGradesDrop()
    {
        Assert.True(LetterGrade.APlus.ToColor().G > LetterGrade.APlus.ToColor().R);
        Assert.True(LetterGrade.F.ToColor().R > LetterGrade.F.ToColor().G);
    }
}

public class SeventeenLandsClientTests
{
    private static SeventeenLandsClient Client(FakeHttp http, int attempts = 5) =>
        new(new HttpClient(http), FakeHttp.NoWaitRetry(attempts), new Uri("https://files.test/game_data/"));

    [Fact]
    public async Task Probe_FindsPublishedFiles_AndTreatsMissingOnesAsNone()
    {
        var file = GameFiles.Gzip(GameFiles.Set(2).Csv);
        var http = new FakeHttp()
            .OnRequest("/game_data/game_data_public.TST.PremierDraft.csv.gz", GameFiles.Serve(file, "\"v1\""))
            .On("/game_data/game_data_public.TST.QuickDraft.csv.gz", FakeHttp.Status(HttpStatusCode.ServiceUnavailable), FakeHttp.Status(HttpStatusCode.Forbidden));

        var found = await Client(http).FindFilesAsync("tst");

        var only = Assert.Single(found);
        Assert.Equal("PremierDraft", only.Format);
        Assert.Equal("\"v1\"", only.Version);
        Assert.Equal(file.Length, only.Size);
        Assert.Equal(2, http.CountFor("/game_data/game_data_public.TST.QuickDraft")); // 503 retried, then 403 = not published
    }

    [Fact]
    public async Task Download_ResumesAfterADroppedConnection()
    {
        var (_, csv) = GameFiles.Set(3);
        var file = GameFiles.Gzip(csv);
        var http = new FakeHttp().OnRequest("/game_data/", GameFiles.Serve(file, "\"v1\"", breakFirstGetAfter: file.Length / 2));
        var client = Client(http);
        var probe = (await client.ProbeAsync("TST", "PremierDraft"))!;

        var totals = await client.LoadTotalsAsync(probe, Path.Combine(Path.GetTempPath(), $"dl-{Guid.NewGuid():N}.gz"));

        var gets = http.Messages.Where(m => m.Method == HttpMethod.Get).ToList();
        Assert.Equal(2, gets.Count);
        Assert.Equal(file.Length / 2, gets[1].Headers.Range!.Ranges.First().From); // resumed, not restarted
        Assert.Equal(3 * 1200, totals.TotalGames);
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
        Assert.Equal(2, http.CountFor("/cards/search?page=2"));
    }

    [Fact]
    public async Task DraftSetList_HasNamesAndBonusSheets_NewestFirst_NoTokensOrFutureSets()
    {
        var json = """
            {"data":[
              {"code":"tst","name":"Test Set","set_type":"expansion","released_at":"2026-10-01"},
              {"code":"ttst","name":"Test Set Tokens","set_type":"token","released_at":"2026-10-01","parent_set_code":"tst"},
              {"code":"bst","name":"Test Set Bonus","set_type":"masterpiece","released_at":"2026-10-01","parent_set_code":"tst"},
              {"code":"old","name":"Old Core","set_type":"core","released_at":"2024-07-01"},
              {"code":"fut","name":"Future Set","set_type":"expansion","released_at":"2027-02-01"},
              {"code":"cmd","name":"Commander Deck","set_type":"commander","released_at":"2026-10-01"}
            ]}
            """;
        var client = new ScryfallClient(new HttpClient(new FakeHttp().On("/sets", FakeHttp.Json(json))), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero };

        var sets = await client.GetDraftSetsAsync(new DateOnly(2026, 12, 20));

        Assert.Equal(["TST", "OLD"], sets.Select(s => s.Code));
        Assert.Equal("Test Set", sets[0].Name);
        Assert.Equal(["BST"], sets[0].BonusSets);
    }

    [Fact]
    public async Task ImageDownload_IsRetried()
    {
        var http = new FakeHttp().On("/img/a.jpg", FakeHttp.Throws(), FakeHttp.Status(HttpStatusCode.InternalServerError), FakeHttp.Bytes([1, 2, 3]));
        var client = new ScryfallClient(new HttpClient(http), FakeHttp.NoWaitRetry()) { MinSpacing = TimeSpan.Zero };

        Assert.Equal([1, 2, 3], await client.DownloadImageAsync("https://cards.scryfall.io/img/a.jpg"));
        Assert.Equal(3, http.CountFor("/img/a.jpg"));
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

    private static (GrayImage, Chroma?) Decode(byte[] b) =>
        (new GrayImage(BitConverter.ToInt32(b, 0), BitConverter.ToInt32(b, 4), b[8..]), null);

    [Fact]
    public void TotalsAndFingerprints_RoundTrip()
    {
        var db = new CardDatabase(Conn);
        var totals = TestImages.BuildTotals(5);
        var when = new DateTime(2026, 12, 1, 3, 4, 5, DateTimeKind.Utc);
        db.SaveTotals("TST", "PremierDraft", totals, "\"v1\"", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), when);
        var fp = CardFingerprint.Compute(TestImages.ReferenceImage(3));
        db.SaveFingerprint("TST", new StoredFingerprint("A", "id-a", "https://img/a", fp));

        var loaded = db.LoadTotals("TST", "PremierDraft")!;
        var fps = db.LoadFingerprints("TST");

        Assert.Equal(when, loaded.CheckedUtc);
        Assert.Equal("\"v1\"", loaded.Version);
        Assert.Equal(totals.Names, loaded.Totals.Names);
        Assert.Equal(totals.TotalGames, loaded.Totals.TotalGames);
        Assert.Equal(totals.Ratings(DeckColors.Blue), loaded.Totals.Ratings(DeckColors.Blue));
        var f = fps["id-a"].Fingerprint;
        Assert.Equal((fp.FullHash, fp.ArtHash, fp.Border), (f.FullHash, f.ArtHash, f.Border));
        Assert.Equal(fp.Layout, f.Layout);
        Assert.Equal(fp.ArtColor, f.ArtColor);
        Assert.Null(db.LoadTotals("TST", "QuickDraft"));
    }

    private static string ScryfallJson(int n) => JsonSerializer.Serialize(new
    {
        has_more = false,
        data = Enumerable.Range(1, n).Select(i => new
        {
            id = $"id{i}", name = TestImages.NameFor(i), set = "tst",
            image_uris = new { normal = $"https://cards.scryfall.io/normal/{i}.jpg" },
        }),
    });

    private sealed class Site
    {
        public readonly FakeHttp Http = new();
        public Site(int n, string etag = "\"v1\"", bool flaky = false, int brokenImage = -1, bool gameFile = true, int notInGames = 0)
        {
            // The first n cards are in the 17Lands games; the next notInGames are on Scryfall only (e.g. starter decks).
            int listed = n + notInGames;
            if (gameFile) Http.OnRequest("/game_data/game_data_public.TST.PremierDraft", GameFiles.Serve(GameFiles.Gzip(GameFiles.Set(n).Csv), etag));
            else Http.On("/game_data/", FakeHttp.Status(HttpStatusCode.Forbidden));
            if (flaky) Http.On("/cards/search", FakeHttp.Throws(), FakeHttp.Json(ScryfallJson(listed)));
            else Http.On("/cards/search", FakeHttp.Json(ScryfallJson(listed)));
            for (int i = 1; i <= listed; i++)
            {
                var bytes = Encode(TestImages.ReferenceImage(i));
                if (i == brokenImage) Http.On($"/normal/{i}.jpg", FakeHttp.Status(HttpStatusCode.ServiceUnavailable));
                else if (flaky) Http.On($"/normal/{i}.jpg", FakeHttp.Status(HttpStatusCode.ServiceUnavailable), FakeHttp.Bytes(bytes));
                else Http.On($"/normal/{i}.jpg", FakeHttp.Bytes(bytes));
            }
        }
        public int Gets(string prefix) => Http.Messages.Count(m => m.Method == HttpMethod.Get && m.RequestUri!.PathAndQuery.StartsWith(prefix));
    }

    private SetLoader Loader(Site site, TimeSpan? checkInterval = null, int attempts = 5, long trimFrom = 20_000) => new(
        new SeventeenLandsClient(new HttpClient(site.Http), FakeHttp.NoWaitRetry(attempts), new Uri("https://files.test/game_data/")),
        new ScryfallClient(new HttpClient(site.Http), FakeHttp.NoWaitRetry(attempts)) { MinSpacing = TimeSpan.Zero },
        new CardDatabase(Conn), Decode) { CheckInterval = checkInterval ?? TimeSpan.FromHours(24), MinGamesToTrimCardList = trimFrom };

    [Fact]
    public async Task CardsNeverSeenIn17LandsGames_AreNotDownloaded_OnceTheFileHasEnoughGames()
    {
        var site = new Site(4, notInGames: 2);
        var set = await Loader(site, trimFrom: 1000).LoadAsync("TST", "PremierDraft");
        Assert.Equal(4, set.Index.ReferenceCount);
        Assert.Equal(4, site.Gets("/normal/"));
    }

    [Fact]
    public async Task WithFewGames_EveryCardOfTheSetIsDownloaded()
    {
        var site = new Site(4, notInGames: 2);
        var set = await Loader(site, trimFrom: 1_000_000).LoadAsync("TST", "PremierDraft");
        Assert.Equal(6, set.Index.ReferenceCount);
    }

    [Fact]
    public async Task LoadsSet_FromTheWholeGameFile_WithGradesAndPictures()
    {
        var site = new Site(12, flaky: true); // at least RatingsView.FewestGradedCards, so colour pairs are not pooled

        var set = await Loader(site).LoadAsync("tst", "PremierDraft");

        Assert.Equal("TST", set.SetCode);
        Assert.Equal(12, set.Index.ReferenceCount);
        Assert.Equal(12 * 1200, set.Totals.TotalGames);
        Assert.Empty(set.Warnings);
        var all = set.RatingsFor(DeckColors.None);
        Assert.Equal(12, all.GradedCards);
        Assert.Null(all.For("Plains")!.Rating.Grade); // basic land: n/a
        // In white-blue decks card 6 is the best; in black-red decks it is the worst.
        var wu = set.RatingsFor(DeckColors.White | DeckColors.Blue);
        var br = set.RatingsFor(DeckColors.Black | DeckColors.Red);
        Assert.False(wu.TooFewGames);
        Assert.True(wu.For(TestImages.NameFor(12))!.Rating.Grade > wu.For(TestImages.NameFor(1))!.Rating.Grade);
        Assert.True(br.For(TestImages.NameFor(12))!.Rating.Grade < br.For(TestImages.NameFor(1))!.Rating.Grade);
    }

    [Fact]
    public async Task SecondLoad_UsesTheCache_AndOnlyRedownloadsWhen17LandsUpdatesTheFile()
    {
        await Loader(new Site(4)).LoadAsync("TST", "PremierDraft");

        var fresh = new Site(4);
        await Loader(fresh).LoadAsync("TST", "PremierDraft");
        Assert.DoesNotContain(fresh.Http.Messages, m => m.RequestUri!.AbsolutePath.StartsWith("/game_data/")); // checked recently: no request
        Assert.Equal(0, fresh.Gets("/normal/"));                                                           // pictures cached

        var unchanged = new Site(4);
        await Loader(unchanged, checkInterval: TimeSpan.Zero).LoadAsync("TST", "PremierDraft");
        Assert.Equal(0, unchanged.Gets("/game_data/")); // HEAD only: same ETag

        var updated = new Site(5, etag: "\"v2\"");
        var set = await Loader(updated, checkInterval: TimeSpan.Zero).LoadAsync("TST", "PremierDraft");
        Assert.Equal(1, updated.Gets("/game_data/"));
        Assert.Equal(5 * 1200, set.Totals.TotalGames);
    }

    [Fact]
    public async Task WhenSitesAreDown_FallsBackToCache()
    {
        await Loader(new Site(4)).LoadAsync("TST", "PremierDraft");
        var down = new Site(0);
        down.Http.On("/", FakeHttp.Status(HttpStatusCode.ServiceUnavailable));
        var downOnly = new FakeHttp().On("/", FakeHttp.Status(HttpStatusCode.ServiceUnavailable));
        var loader = new SetLoader(
            new SeventeenLandsClient(new HttpClient(downOnly), FakeHttp.NoWaitRetry(3), new Uri("https://files.test/game_data/")),
            new ScryfallClient(new HttpClient(downOnly), FakeHttp.NoWaitRetry(3)) { MinSpacing = TimeSpan.Zero },
            new CardDatabase(Conn), Decode) { CheckInterval = TimeSpan.Zero };

        var set = await loader.LoadAsync("TST", "PremierDraft");

        Assert.Equal(4, set.Index.ReferenceCount);
        Assert.Equal(4, set.RatingsFor(DeckColors.None).GradedCards);
        Assert.Contains(set.Warnings, w => w.Contains("17Lands unreachable"));
        Assert.Contains(set.Warnings, w => w.Contains("Scryfall card list"));
    }

    [Fact]
    public async Task SetWithoutPublishedGameData_GivesAClearMessage()
    {
        var ex = await Assert.ThrowsAsync<NoGameDataException>(() => Loader(new Site(3, gameFile: false)).LoadAsync("TST", "PremierDraft"));
        Assert.Contains("three weeks", ex.Message);
    }

    [Fact]
    public async Task OneBrokenPicture_DoesNotFailTheWholeSet()
    {
        var set = await Loader(new Site(5, brokenImage: 3)).LoadAsync("TST", "PremierDraft");
        Assert.Equal(4, set.Index.ReferenceCount);
        Assert.Equal(1, set.MissingPictures);
        Assert.Contains(set.Warnings, w => w.Contains(TestImages.NameFor(3)));
    }

    [Theory]
    [InlineData("https://cards.17landscapes.com/display/front/8/d/8d8432a7-1c8a-4cfb-947c-ecf9791063eb.webp?1783909131",
                "https://cards.scryfall.io/normal/front/8/d/8d8432a7-1c8a-4cfb-947c-ecf9791063eb.jpg")]
    [InlineData("https://example.com/other.webp", null)]
    [InlineData("https://example.com/card.jpg", "https://example.com/card.jpg")]
    [InlineData(null, null)]
    public void SeventeenLandsImageLinks_AreRewrittenToScryfallJpegs(string? input, string? expected) =>
        Assert.Equal(expected, SetLoader.ToScryfallImageUrl(input));
}
