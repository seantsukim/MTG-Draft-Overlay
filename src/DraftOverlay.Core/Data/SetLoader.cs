using DraftOverlay.Core.Detection;
using System.Text.RegularExpressions;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Data;

public sealed record LoadProgress(string Message, int Done, int Total);

public sealed record SetLoadResult(CardIndex Index, int RatedCards, int ReferenceCards, IReadOnlyList<string> Warnings);

/// <summary>
/// Builds the <see cref="CardIndex"/> for a chosen set:
///   1. 17Lands ratings (cached in SQLite; refreshed when older than <see cref="RatingsMaxAge"/>; cache used if 17Lands is down)
///   2. letter grades
///   3. Scryfall card list + reference images, fingerprinted once and cached in SQLite.
/// Every network call goes through <see cref="RetryPolicy"/>; a single card that still fails is skipped and reported
/// rather than failing the whole set.
/// </summary>
public sealed class SetLoader
{
    private readonly SeventeenLandsClient _lands;
    private readonly ScryfallClient _scryfall;
    private readonly CardDatabase _db;
    private readonly Func<byte[], GrayImage> _decode;
    private readonly GradeCalculator _grades;

    public TimeSpan RatingsMaxAge { get; init; } = TimeSpan.FromHours(6);
    public int MaxParallelDownloads { get; init; } = 4;

    public SetLoader(SeventeenLandsClient lands, ScryfallClient scryfall, CardDatabase db,
        Func<byte[], GrayImage> decodeImage, GradeCalculator? grades = null)
    {
        _lands = lands;
        _scryfall = scryfall;
        _db = db;
        _decode = decodeImage;
        _grades = grades ?? new GradeCalculator();
    }

    private static readonly Regex ScryfallPath = new(@"/(front|back)/([0-9a-f])/([0-9a-f])/([0-9a-f-]{36})\.", RegexOptions.Compiled);

    /// <summary>
    /// 17Lands links card images on its own CDN as .webp, which Windows GDI cannot decode. The path contains the
    /// Scryfall id, so it is rewritten to the matching Scryfall JPEG. Returns null if the link is unusable.
    /// </summary>
    public static string? ToScryfallImageUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var m = ScryfallPath.Match(url);
        if (m.Success)
            return $"https://cards.scryfall.io/normal/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}/{m.Groups[4].Value}.jpg";
        return url.Contains(".webp", StringComparison.OrdinalIgnoreCase) ? null : url;
    }

    public async Task<SetLoadResult> LoadAsync(string setCode, string format, IProgress<LoadProgress>? progress = null,
        CancellationToken ct = default)
    {
        setCode = setCode.Trim().ToUpperInvariant();
        var warnings = new List<string>();

        // 1. Ratings
        progress?.Report(new LoadProgress($"Fetching 17Lands ratings for {setCode} ({format})...", 0, 0));
        var (cached, fetchedUtc) = _db.LoadRatings(setCode, format);
        IReadOnlyList<CardRating> ratings;
        if (cached.Count > 0 && fetchedUtc is { } f && DateTime.UtcNow - f < RatingsMaxAge)
        {
            ratings = cached;
        }
        else
        {
            try
            {
                ratings = await _lands.GetCardRatingsAsync(setCode, format, ct: ct).ConfigureAwait(false);
                _db.SaveRatings(setCode, format, ratings, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (cached.Count == 0) throw new InvalidOperationException($"Could not get 17Lands data for {setCode}: {ex.Message}", ex);
                warnings.Add($"17Lands unreachable ({ex.Message}); using cached ratings from {fetchedUtc:g} UTC.");
                ratings = cached;
            }
        }
        if (ratings.Count == 0) warnings.Add($"17Lands returned no cards for {setCode} {format}.");
        ratings = _grades.Apply(ratings);
        if (ratings.Count > 0 && ratings.All(r => r.Grade is null))
            warnings.Add($"17Lands has no cards with enough games to grade for {setCode} {format}. It currently serves public " +
                         "data mainly for the newest set and format; cards will be recognised but shown without a grade.");

        // 2. Which cards need a reference fingerprint
        var fingerprints = _db.LoadFingerprints(setCode);
        var wanted = new Dictionary<string, ScryfallCard>();
        progress?.Report(new LoadProgress($"Fetching Scryfall card list for {setCode}...", 0, 0));
        bool scryfallOk = true;
        try
        {
            foreach (var c in await _scryfall.GetSetCardsAsync(setCode, ct).ConfigureAwait(false))
                wanted.TryAdd(CardRating.NameKey(c.Name), c);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            scryfallOk = false;
            warnings.Add($"Scryfall set list failed ({ex.Message}); using cached images only.");
        }

        // Cards 17Lands rates for this set that are not in the Scryfall set (bonus sheet / special guests).
        foreach (var r in ratings)
        {
            if (wanted.ContainsKey(r.Key) || fingerprints.ContainsKey(r.Key)) continue;
            if (!scryfallOk)
            {
                // Do not hammer a site that is already failing; 17Lands' own image link is good enough.
                if (ToScryfallImageUrl(r.ImageUrl) is { } fallback) wanted[r.Key] = new ScryfallCard("17lands", r.Name, setCode, fallback);
                continue;
            }
            try
            {
                var byName = await _scryfall.GetByNameAsync(r.Name, ct).ConfigureAwait(false);
                if (byName is not null) wanted[r.Key] = byName;
                else if (ToScryfallImageUrl(r.ImageUrl) is { } url) wanted[r.Key] = new ScryfallCard("17lands", r.Name, setCode, url);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (ToScryfallImageUrl(r.ImageUrl) is { } url) wanted[r.Key] = new ScryfallCard("17lands", r.Name, setCode, url);
                else warnings.Add($"No image for '{r.Name}': {ex.Message}");
            }
        }

        // 3. Download + fingerprint what is missing from the cache
        var missing = wanted.Where(kv => !fingerprints.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
        int done = 0, failed = 0;
        var gate = new object();
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads, CancellationToken = ct },
            async (card, c) =>
            {
                try
                {
                    var bytes = await _scryfall.DownloadImageAsync(card.ImageUrl, c).ConfigureAwait(false);
                    var fp = CardFingerprint.Compute(_decode(bytes));
                    var stored = new StoredFingerprint(card.Name, card.Id, card.ImageUrl, fp);
                    lock (gate)
                    {
                        _db.SaveFingerprint(setCode, stored);
                        fingerprints[CardRating.NameKey(card.Name)] = stored;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !c.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failed);
                    lock (gate) warnings.Add($"Image for '{card.Name}' failed after retries: {ex.Message}");
                }
                int n = Interlocked.Increment(ref done);
                progress?.Report(new LoadProgress($"Downloading card images {n}/{missing.Count}...", n, missing.Count));
            }).ConfigureAwait(false);

        var refs = fingerprints.Values.Select(v => new ReferenceCard(v.Name, v.Fingerprint)).ToList();
        if (refs.Count == 0) throw new InvalidOperationException($"No card images available for {setCode}; cannot detect cards.");
        var index = new CardIndex(setCode, refs, ratings);
        int rated = ratings.Count(r => r.Grade is not null);
        progress?.Report(new LoadProgress($"{setCode} ready: {refs.Count} cards, {rated} graded.", refs.Count, refs.Count));
        return new SetLoadResult(index, rated, refs.Count, warnings);
    }
}
