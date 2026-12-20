using System.Text.RegularExpressions;
using DraftOverlay.Core.Detection;
using DraftOverlay.Core.Imaging;

namespace DraftOverlay.Core.Data;

/// <summary>Progress for the UI. <see cref="Fraction"/> is null while the length of a step is unknown.</summary>
public sealed record LoadProgress(string Message, double? Fraction);

/// <summary>Turns a JPEG or PNG into brightness and colour planes. Supplied by the app (Windows' own decoder).</summary>
public delegate (GrayImage Luma, Chroma? Chroma) ImageDecoder(byte[] file);

/// <summary>Thrown when 17Lands has no public game file for the set and format (yet).</summary>
public sealed class NoGameDataException(string message) : Exception(message);

/// <summary>Everything the overlay needs for one set and format.</summary>
public sealed class LoadedSet(string setCode, string format, CardIndex index, GameTotals totals, DateTimeOffset? published,
    int missingPictures, IReadOnlyList<string> warnings)
{
    public string SetCode { get; } = setCode;
    public string Format { get; } = format;
    public CardIndex Index { get; } = index;
    public GameTotals Totals { get; } = totals;
    /// <summary>When 17Lands last updated the game file.</summary>
    public DateTimeOffset? Published { get; } = published;
    public int MissingPictures { get; } = missingPictures;
    public IReadOnlyList<string> Warnings { get; } = warnings;

    /// <summary>Numbers for a choice of deck colours: sums stored counts, so it is cheap to call on every click.</summary>
    public RatingsView RatingsFor(DeckColors colors) => RatingsView.Build(Totals, colors);
}

/// <summary>
/// Gets a set ready:
///   1. 17Lands game counts: from the local cache when 17Lands' file has not changed, otherwise by downloading the
///      public game file for the set and format (all games ever recorded) and adding it up.
///   2. Scryfall reference pictures for the set and its bonus sheets, fingerprinted once and cached.
/// Every network call is retried; one card picture that still fails is skipped and reported instead of failing the set.
/// </summary>
public sealed class SetLoader
{
    private readonly SeventeenLandsClient _lands;
    private readonly ScryfallClient _scryfall;
    private readonly CardDatabase _db;
    private readonly ImageDecoder _decode;
    private readonly string _tempFolder;

    /// <summary>How long a cached file is trusted before asking 17Lands whether it changed.</summary>
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromHours(24);
    public int MaxParallelDownloads { get; init; } = 4;
    /// <summary>Games in the 17Lands file from which cards it never saw are left out of the picture download.</summary>
    public long MinGamesToTrimCardList { get; init; } = 20_000;

    public SetLoader(SeventeenLandsClient lands, ScryfallClient scryfall, CardDatabase db, ImageDecoder decode, string? tempFolder = null)
    {
        (_lands, _scryfall, _db, _decode) = (lands, scryfall, db, decode);
        _tempFolder = tempFolder ?? Path.Combine(Path.GetTempPath(), "MtgDraftOverlay");
    }

    public async Task<LoadedSet> LoadAsync(string setCode, string format, IReadOnlyList<string>? bonusSets = null,
        IProgress<LoadProgress>? progress = null, CancellationToken ct = default)
    {
        setCode = setCode.Trim().ToUpperInvariant();
        var warnings = new List<string>();

        var stored = await GetTotalsAsync(setCode, format, warnings, progress, ct).ConfigureAwait(false);
        var totals = stored.Totals;

        // Reference pictures: the set, its bonus sheets, and any other card 17Lands saw in this set's games.
        progress?.Report(new LoadProgress("Getting the card list from Scryfall...", null));
        var fingerprints = _db.LoadFingerprints(setCode);
        var wanted = new Dictionary<string, ScryfallCard>();
        bool scryfallOk = true;
        foreach (var code in new[] { setCode }.Concat(bonusSets ?? []))
        {
            try
            {
                foreach (var c in await _scryfall.GetSetCardsAsync(code, ct).ConfigureAwait(false))
                    wanted.TryAdd(c.Id, c); // every printing: regular, borderless, showcase...
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                scryfallOk = false;
                warnings.Add($"Scryfall card list for {code} failed ({ex.Message}); using pictures already downloaded.");
            }
        }
        var overall = totals.Ratings(DeckColors.None);
        if (scryfallOk)
        {
            var covered = wanted.Values.Select(c => CardRating.NameKey(c.Name))
                .Concat(fingerprints.Values.Select(f => CardRating.NameKey(f.Name))).ToHashSet();
            foreach (var r in overall.Where(r => r.GihGames > 0 && !CardRating.IsBasicLand(r.Name) && !covered.Contains(r.Key)))
            {
                try
                {
                    foreach (var print in await _scryfall.GetNewestPrintsAsync(r.Name, ct: ct).ConfigureAwait(false))
                        wanted.TryAdd(print.Id, print);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    warnings.Add($"No picture for '{r.Name}': {ex.Message}");
                }
            }
        }

        // A set's Scryfall list also holds cards that are never in draft packs (starter decks, promos, bonus sheets of
        // other products). With a well-filled 17Lands file, only cards seen in its games are worth a picture: this cuts
        // the first download by more than half. A thin file (a new set, a small format) keeps them all.
        if (totals.TotalGames >= MinGamesToTrimCardList)
        {
            var played = overall.Where(r => r.GihGames > 0).Select(r => r.Key).ToHashSet();
            foreach (var (id, card) in wanted.ToList())
                if (!played.Contains(CardRating.NameKey(card.Name))) wanted.Remove(id);
        }

        var missing = wanted.Where(kv => !fingerprints.ContainsKey(kv.Key)).Select(kv => kv.Value).ToList();
        int done = 0, failed = 0;
        var gate = new object();
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads, CancellationToken = ct },
            async (card, c) =>
            {
                try
                {
                    var bytes = await _scryfall.DownloadImageAsync(card.ImageUrl, c).ConfigureAwait(false);
                    var (luma, chroma) = _decode(bytes);
                    var stored = new StoredFingerprint(card.Name, card.Id, card.ImageUrl, CardFingerprint.Compute(luma, chroma));
                    lock (gate)
                    {
                        _db.SaveFingerprint(setCode, stored);
                        fingerprints[card.Id] = stored;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !c.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failed);
                    lock (gate) warnings.Add($"Picture of '{card.Name}' failed after retries: {ex.Message}");
                }
                int n = Interlocked.Increment(ref done);
                progress?.Report(new LoadProgress($"Downloading card pictures {n} of {missing.Count}...", (double)n / missing.Count));
            }).ConfigureAwait(false);

        var refs = fingerprints.Values.Select(v => new ReferenceCard(v.Name, v.Fingerprint)).ToList();
        if (refs.Count == 0) throw new InvalidOperationException($"No card pictures available for {setCode}, so cards cannot be recognised.");
        if (overall.All(r => r.Grade is null))
            warnings.Add($"17Lands' {format} file for {setCode} has too few games to grade any card.");
        progress?.Report(new LoadProgress($"{setCode} ready.", 1));
        return new LoadedSet(setCode, format, new CardIndex(setCode, refs), totals, stored.Published, failed, warnings);
    }

    private async Task<StoredTotals> GetTotalsAsync(string setCode, string format, List<string> warnings,
        IProgress<LoadProgress>? progress, CancellationToken ct)
    {
        var cached = _db.LoadTotals(setCode, format);
        if (cached is not null && DateTime.UtcNow - cached.CheckedUtc < CheckInterval) return cached;

        progress?.Report(new LoadProgress($"Checking 17Lands for {setCode} {format} game data...", null));
        GameDataFile? file;
        try
        {
            file = await _lands.ProbeAsync(setCode, format, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (cached is null) throw new InvalidOperationException($"Could not reach 17Lands: {ex.Message}", ex);
            warnings.Add($"17Lands unreachable ({ex.Message}); showing stored numbers.");
            return cached;
        }
        if (file is null)
        {
            if (cached is not null) return cached;
            throw new NoGameDataException(
                $"17Lands has not published {format} game data for {setCode} yet. Files usually appear about three weeks " +
                "after a set's release. Try another format, or an earlier set.");
        }
        if (cached is not null && cached.Version is not null && cached.Version == file.Version)
        {
            _db.TouchTotals(setCode, format, DateTime.UtcNow);
            return cached;
        }

        try
        {
            string size = file.Size is long s ? $" ({s / 1_048_576.0:0} MB)" : "";
            var download = new Progress<(long Done, long? Total)>(p => progress?.Report(new LoadProgress(
                $"Downloading 17Lands {setCode} {format} game data{size}...", p.Total > 0 ? (double)p.Done / p.Total : null)));
            var path = Path.Combine(_tempFolder, $"{setCode}.{format}.csv.gz");
            var totalsTask = _lands.LoadTotalsAsync(file, path, download, ct);
            var totals = await totalsTask.ConfigureAwait(false);
            progress?.Report(new LoadProgress($"Added up {totals.TotalGames:N0} games.", null));
            _db.SaveTotals(setCode, format, totals, file.Version, file.LastModified, DateTime.UtcNow);
            return new StoredTotals(totals, file.Version, file.LastModified, DateTime.UtcNow);
        }
        catch (Exception ex) when (cached is not null && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
        {
            warnings.Add($"Updating 17Lands data failed ({ex.Message}); showing stored numbers.");
            return cached;
        }
    }

    private static readonly Regex ScryfallPath = new(@"/(front|back)/([0-9a-f])/([0-9a-f])/([0-9a-f-]{36})\.", RegexOptions.Compiled);

    /// <summary>Rewrites a 17Lands .webp card link to the matching Scryfall JPEG (Windows cannot decode WebP).</summary>
    public static string? ToScryfallImageUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var m = ScryfallPath.Match(url);
        if (m.Success)
            return $"https://cards.scryfall.io/normal/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}/{m.Groups[4].Value}.jpg";
        return url.Contains(".webp", StringComparison.OrdinalIgnoreCase) ? null : url;
    }
}
