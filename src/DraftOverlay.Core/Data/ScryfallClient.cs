using System.Text.Json;

namespace DraftOverlay.Core.Data;

public sealed record ScryfallCard(string Id, string Name, string SetCode, string ImageUrl);

/// <summary>A draftable set. <see cref="BonusSets"/> are companion sheets whose cards appear in the same boosters.</summary>
public sealed record DraftSet(string Code, string Name, DateOnly? Released, IReadOnlyList<string> BonusSets)
{
    public override string ToString() => $"{Code}  {Name}";
}

/// <summary>
/// Scryfall REST client used only to get the reference images that card detection matches against.
/// Follows Scryfall's API rules: a descriptive User-Agent and Accept header, and at most ~10 requests per second
/// (requests are spaced by <see cref="MinSpacing"/>). Image downloads from cards.scryfall.io are not rate limited
/// by Scryfall but are still spaced to be polite.
/// </summary>
public sealed class ScryfallClient
{
    public static readonly Uri DefaultBase = new("https://api.scryfall.com/");
    public TimeSpan MinSpacing { get; init; } = TimeSpan.FromMilliseconds(100);

    private readonly HttpClient _http;
    private readonly RetryPolicy _retry;
    private readonly Uri _base;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastRequest = DateTime.MinValue;

    public ScryfallClient(HttpClient http, RetryPolicy? retry = null, Uri? baseUri = null)
    {
        _http = http;
        _retry = retry ?? new RetryPolicy();
        _base = baseUri ?? DefaultBase;
    }

    private static readonly HashSet<string> MainTypes = ["expansion", "core", "draft_innovation", "masters"];
    private static readonly HashSet<string> BonusTypes = ["masterpiece", "spellbook", "expansion", "draft_innovation"];

    /// <summary>Released sets that are drafted, newest first, each with its bonus-sheet sets.</summary>
    public Task<IReadOnlyList<DraftSet>> GetDraftSetsAsync(DateOnly today, CancellationToken ct = default) =>
        _retry.ExecuteAsync<IReadOnlyList<DraftSet>>(async c =>
        {
            using var doc = await GetJsonAsync(new Uri(_base, "sets"), "Scryfall set list", c, notFoundIsEmpty: false).ConfigureAwait(false);
            return ParseDraftSets(doc!.RootElement, today);
        }, ct);

    internal static IReadOnlyList<DraftSet> ParseDraftSets(JsonElement root, DateOnly today)
    {
        var all = new List<(string Code, string Name, string Type, DateOnly? Released, string? Parent, bool Digital)>();
        foreach (var e in root.GetProperty("data").EnumerateArray())
        {
            string? code = e.TryGetProperty("code", out var c) ? c.GetString() : null;
            string? name = e.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (code is null || name is null) continue;
            DateOnly? released = e.TryGetProperty("released_at", out var r) && DateOnly.TryParse(r.GetString(), out var d) ? d : null;
            all.Add((code.ToUpperInvariant(), name, e.TryGetProperty("set_type", out var t) ? t.GetString() ?? "" : "", released,
                e.TryGetProperty("parent_set_code", out var p) ? p.GetString()?.ToUpperInvariant() : null,
                e.TryGetProperty("digital", out var dg) && dg.ValueKind == JsonValueKind.True));
        }
        return all
            .Where(s => MainTypes.Contains(s.Type) && s.Parent is null && s.Released is { } rel && rel <= today && rel.Year >= 2019)
            .OrderByDescending(s => s.Released)
            .Select(s => new DraftSet(s.Code, s.Name, s.Released,
                all.Where(b => b.Parent == s.Code && BonusTypes.Contains(b.Type)).Select(b => b.Code).ToList()))
            .ToList();
    }

    /// <summary>
    /// Every printing in a set (following pagination), so borderless, showcase and extended-art versions are
    /// recognised too. Double-faced cards use their front face image.
    /// </summary>
    public Task<IReadOnlyList<ScryfallCard>> GetSetCardsAsync(string setCode, CancellationToken ct = default) =>
        SearchAsync($"set:{setCode.ToLowerInvariant()}", "order=set", int.MaxValue, setCode, ct);

    /// <summary>
    /// The newest printings of a card, for 17Lands cards that live outside the set (Special Guests, bonus sheets,
    /// reprints): a draft shows the printing made for it, which is usually one of the newest.
    /// </summary>
    public Task<IReadOnlyList<ScryfallCard>> GetNewestPrintsAsync(string name, int max = 3, CancellationToken ct = default) =>
        SearchAsync($"!\"{name}\"", "order=released&dir=desc", max, $"'{name}'", ct);

    private async Task<IReadOnlyList<ScryfallCard>> SearchAsync(string query, string order, int max, string what, CancellationToken ct)
    {
        var cards = new List<ScryfallCard>();
        var setCode = what;
        Uri? next = new(_base, $"cards/search?q={Uri.EscapeDataString(query)}&unique=prints&include_extras=true&include_variations=true&{order}");
        while (next is not null)
        {
            var page = next;
            (List<ScryfallCard> pageCards, Uri? nextPage) = await _retry.ExecuteAsync(async c =>
            {
                using var doc = await GetJsonAsync(page, $"Scryfall search for {setCode}", c, notFoundIsEmpty: true).ConfigureAwait(false);
                if (doc is null) return (new List<ScryfallCard>(), (Uri?)null);
                var root = doc.RootElement;
                var list = new List<ScryfallCard>();
                if (root.TryGetProperty("data", out var data))
                    foreach (var card in data.EnumerateArray())
                        if (Parse(card) is { } parsed) list.Add(parsed);
                Uri? nextUri = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True &&
                               root.TryGetProperty("next_page", out var np) && np.GetString() is { } s
                    ? new Uri(s) : null;
                return (list, nextUri);
            }, ct).ConfigureAwait(false);
            cards.AddRange(pageCards);
            next = cards.Count >= max ? null : nextPage;
        }
        return cards.Count > max ? cards.GetRange(0, max) : cards;
    }

    /// <summary>Exact-name lookup, for 17Lands cards that live outside the main set (bonus sheets, special guests).</summary>
    public Task<ScryfallCard?> GetByNameAsync(string name, CancellationToken ct = default) =>
        _retry.ExecuteAsync(async c =>
        {
            using var doc = await GetJsonAsync(new Uri(_base, $"cards/named?exact={Uri.EscapeDataString(name)}"),
                $"Scryfall lookup '{name}'", c, notFoundIsEmpty: true).ConfigureAwait(false);
            return doc is null ? null : Parse(doc.RootElement);
        }, ct);

    public Task<byte[]> DownloadImageAsync(string url, CancellationToken ct = default) =>
        _retry.ExecuteAsync(async c =>
        {
            await ThrottleAsync(c).ConfigureAwait(false);
            using var resp = await _http.GetAsync(url, c).ConfigureAwait(false);
            RetryPolicy.EnsureSuccess(resp, $"Image download {url}");
            return await resp.Content.ReadAsByteArrayAsync(c).ConfigureAwait(false);
        }, ct);

    internal static ScryfallCard? Parse(JsonElement card)
    {
        string? id = card.TryGetProperty("id", out var i) ? i.GetString() : null;
        string? name = card.TryGetProperty("name", out var n) ? n.GetString() : null;
        string set = card.TryGetProperty("set", out var s) ? s.GetString() ?? "" : "";
        string? image = ImageOf(card);
        if (image is null && card.TryGetProperty("card_faces", out var faces) && faces.GetArrayLength() > 0)
            image = ImageOf(faces[0]);
        return id is null || name is null || image is null ? null : new ScryfallCard(id, name, set, image);
    }

    private static string? ImageOf(JsonElement e) =>
        e.TryGetProperty("image_uris", out var uris) && uris.TryGetProperty("normal", out var normal) ? normal.GetString() : null;

    private async Task<JsonDocument?> GetJsonAsync(Uri uri, string what, CancellationToken ct, bool notFoundIsEmpty)
    {
        await ThrottleAsync(ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (notFoundIsEmpty && resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        RetryPolicy.EnsureSuccess(resp, what);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private async Task ThrottleAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _lastRequest + MinSpacing - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
            _lastRequest = DateTime.UtcNow;
        }
        finally { _gate.Release(); }
    }
}
