using System.Globalization;
using System.Text.Json;

namespace DraftOverlay.Core.Data;

/// <summary>
/// Reads the public JSON that backs https://www.17lands.com/card_data. 17Lands has no documented API, so parsing is
/// deliberately tolerant: unknown fields are ignored and missing numbers become null.
///   GET /data/expansions                                    -> ["FDN","DSK",...]
///   GET /card_ratings/data?expansion=FDN&amp;event_type=PremierDraft -> [{ name, color, rarity, ever_drawn_win_rate, ever_drawn_game_count, url }, ...]
/// "ever_drawn_win_rate" is 17Lands' GIH WR (games in hand win rate).
/// </summary>
public sealed class SeventeenLandsClient
{
    public static readonly Uri DefaultBase = new("https://www.17lands.com/");

    /// <summary>Used only if the expansions endpoint is unreachable, so the set picker is never empty.</summary>
    public static readonly IReadOnlyList<string> FallbackSets =
        ["TDM", "DFT", "FDN", "DSK", "BLB", "MH3", "OTJ", "MKM", "LCI", "WOE"];

    public static readonly IReadOnlyList<string> Formats = ["PremierDraft", "TradDraft", "QuickDraft", "Sealed", "TradSealed"];

    private readonly HttpClient _http;
    private readonly RetryPolicy _retry;
    private readonly Uri _base;

    public SeventeenLandsClient(HttpClient http, RetryPolicy? retry = null, Uri? baseUri = null)
    {
        _http = http;
        _retry = retry ?? new RetryPolicy();
        _base = baseUri ?? DefaultBase;
    }

    public Task<IReadOnlyList<string>> GetExpansionsAsync(CancellationToken ct = default) =>
        _retry.ExecuteAsync<IReadOnlyList<string>>(async c =>
        {
            using var doc = await GetJsonAsync(new Uri(_base, "data/expansions"), "17Lands expansions", c).ConfigureAwait(false);
            var sets = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString()))
                    sets.Add(e.GetString()!.Trim().ToUpperInvariant());
            return sets;
        }, ct);

    public Task<IReadOnlyList<CardRating>> GetCardRatingsAsync(string setCode, string format = "PremierDraft",
        DateOnly? startDate = null, CancellationToken ct = default)
    {
        var start = (startDate ?? new DateOnly(2019, 1, 1)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var uri = new Uri(_base,
            $"card_ratings/data?expansion={Uri.EscapeDataString(setCode)}&event_type={Uri.EscapeDataString(format)}" +
            $"&start_date={start}&end_date={end}");
        return _retry.ExecuteAsync<IReadOnlyList<CardRating>>(async c =>
        {
            using var doc = await GetJsonAsync(uri, $"17Lands ratings for {setCode}", c).ConfigureAwait(false);
            return ParseRatings(doc.RootElement);
        }, ct);
    }

    internal static IReadOnlyList<CardRating> ParseRatings(JsonElement root)
    {
        var list = new List<CardRating>();
        if (root.ValueKind != JsonValueKind.Array) throw new FormatException("17Lands ratings: expected a JSON array.");
        foreach (var e in root.EnumerateArray())
        {
            var name = Str(e, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add(new CardRating(
                name,
                Str(e, "color") ?? "",
                Str(e, "rarity") ?? "",
                Num(e, "ever_drawn_win_rate"),
                (int)(Num(e, "ever_drawn_game_count") ?? 0),
                Str(e, "url")));
        }
        return list;
    }

    private async Task<JsonDocument> GetJsonAsync(Uri uri, string what, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Accept.ParseAdd("application/json");
        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        RetryPolicy.EnsureSuccess(resp, what);
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
    }

    private static string? Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
}
