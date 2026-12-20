using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

namespace DraftOverlay.Core.Data;

/// <summary>A published 17Lands game-data file. <see cref="Version"/> (ETag or Last-Modified) changes when 17Lands updates it.</summary>
public sealed record GameDataFile(string SetCode, string Format, Uri Uri, long? Size, string? Version, DateTimeOffset? LastModified);

/// <summary>
/// Gets win rates from the 17Lands public datasets (https://www.17lands.com/public_datasets, CC BY 4.0): one gzip CSV
/// per set and format with every game 17Lands users have played, i.e. the set's whole history rather than a recent
/// window. The JSON behind the Card Data page is marked by 17Lands as for use on 17lands.com only and names these
/// datasets as the source for other tools, so the same statistics are computed here from the files.
/// Files appear a few weeks after a set's release and are refreshed from time to time.
/// </summary>
public sealed class SeventeenLandsClient
{
    public static readonly Uri DefaultBase = new("https://data.17landscapes.com/analysis_data/game_data/");

    /// <summary>Formats 17Lands publishes game data for, most useful first.</summary>
    public static readonly IReadOnlyList<string> Formats =
        ["PremierDraft", "TradDraft", "QuickDraft", "PickTwoDraft", "Sealed", "TradSealed"];

    private readonly HttpClient _http;
    private readonly RetryPolicy _retry;
    private readonly Uri _base;

    public SeventeenLandsClient(HttpClient http, RetryPolicy? retry = null, Uri? baseUri = null)
    {
        _http = http;
        _retry = retry ?? new RetryPolicy();
        _base = baseUri ?? DefaultBase;
    }

    public Uri FileUri(string setCode, string format) =>
        new(_base, $"game_data_public.{setCode.ToUpperInvariant()}.{format}.csv.gz");

    /// <summary>The file for this set and format, or null when 17Lands has not published one.</summary>
    public Task<GameDataFile?> ProbeAsync(string setCode, string format, CancellationToken ct = default)
    {
        var uri = FileUri(setCode, format);
        return _retry.ExecuteAsync(async c =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, uri);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, c).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return null; // S3 answers 403 for missing keys
            RetryPolicy.EnsureSuccess(resp, $"17Lands file check {setCode} {format}");
            var lastModified = resp.Content.Headers.LastModified;
            var version = resp.Headers.ETag?.Tag ?? lastModified?.ToString("R");
            return new GameDataFile(setCode.ToUpperInvariant(), format, uri, resp.Content.Headers.ContentLength, version, lastModified);
        }, ct);
    }

    /// <summary>Formats that have a file for this set, in <see cref="Formats"/> order.</summary>
    public async Task<IReadOnlyList<GameDataFile>> FindFilesAsync(string setCode, CancellationToken ct = default)
    {
        var probes = Formats.Select(f => ProbeAsync(setCode, f, ct));
        return (await Task.WhenAll(probes).ConfigureAwait(false)).OfType<GameDataFile>().ToList();
    }

    /// <summary>
    /// Downloads the file to <paramref name="tempPath"/> (resuming after a dropped connection where the server allows),
    /// adds up every game, and deletes the download.
    /// </summary>
    public async Task<GameTotals> LoadTotalsAsync(GameDataFile file, string tempPath, IProgress<(long Done, long? Total)>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(tempPath)!);
        try
        {
            await DownloadAsync(file, tempPath, progress, ct).ConfigureAwait(false);
            return await Task.Run(() =>
            {
                using var gz = new GZipStream(File.OpenRead(tempPath), CompressionMode.Decompress);
                return GameDataAggregator.Aggregate(gz, ct: ct);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(tempPath); } catch (IOException) { }
        }
    }

    private async Task DownloadAsync(GameDataFile file, string path, IProgress<(long, long?)>? progress, CancellationToken ct)
    {
        await using var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
        await _retry.ExecuteAsync(async c =>
        {
            long from = target.Position;
            using var req = new HttpRequestMessage(HttpMethod.Get, file.Uri);
            if (from > 0)
            {
                req.Headers.Range = new RangeHeaderValue(from, null);
                if (file.Version?.StartsWith('"') == true) req.Headers.IfRange = new RangeConditionHeaderValue(file.Version);
            }
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, c).ConfigureAwait(false);
            RetryPolicy.EnsureSuccess(resp, $"17Lands download {file.SetCode} {file.Format}");
            if (from > 0 && resp.StatusCode != HttpStatusCode.PartialContent)
            {
                target.SetLength(0); // server ignored the range: start over
                target.Position = 0;
            }
            long? total = resp.Content.Headers.ContentRange?.Length ?? (resp.Content.Headers.ContentLength + target.Position);
            await using var body = await resp.Content.ReadAsStreamAsync(c).ConfigureAwait(false);
            var buffer = new byte[1 << 16];
            int n;
            try
            {
                while ((n = await body.ReadAsync(buffer, c).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), c).ConfigureAwait(false);
                    progress?.Report((target.Position, total));
                }
            }
            catch (IOException ex) when (!c.IsCancellationRequested)
            {
                // Dropped mid-download: keep what we have; the retry resumes from target.Position.
                throw new HttpRequestException("Download interrupted: " + ex.Message, ex);
            }
            return true;
        }, ct).ConfigureAwait(false);
    }
}
