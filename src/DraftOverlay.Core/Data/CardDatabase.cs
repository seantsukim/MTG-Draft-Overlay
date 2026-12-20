using System.Globalization;
using DraftOverlay.Core.Imaging;
using Microsoft.Data.Sqlite;

namespace DraftOverlay.Core.Data;

public sealed record StoredFingerprint(string Name, string ScryfallId, string ImageUrl, CardFingerprint Fingerprint);

/// <summary>
/// Local SQLite cache (one row per card, so O(N) storage). Keeps 17Lands ratings and Scryfall fingerprints between
/// runs, so images are downloaded once per set and the overlay still works if a site is down.
/// </summary>
public sealed class CardDatabase
{
    /// <summary>Bump when the fingerprint algorithm changes so stale hashes are recomputed.</summary>
    public const int FingerprintVersion = 2;

    private readonly string _connectionString;

    public CardDatabase(string connectionString)
    {
        _connectionString = connectionString;
        EnsureCreated();
    }

    public static CardDatabase OpenDefault()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MtgDraftOverlay");
        Directory.CreateDirectory(dir);
        return new CardDatabase($"Data Source={Path.Combine(dir, "cards.db")}");
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        return c;
    }

    private void EnsureCreated()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ratings (
                set_code   TEXT NOT NULL,
                format     TEXT NOT NULL,
                name       TEXT NOT NULL,
                color      TEXT NOT NULL,
                rarity     TEXT NOT NULL,
                gih_wr     REAL,
                gih_games  INTEGER NOT NULL,
                image_url  TEXT,
                PRIMARY KEY (set_code, format, name));
            CREATE TABLE IF NOT EXISTS ratings_fetch (
                set_code   TEXT NOT NULL,
                format     TEXT NOT NULL,
                fetched_utc TEXT NOT NULL,
                PRIMARY KEY (set_code, format));
            CREATE TABLE IF NOT EXISTS fingerprints (
                set_code   TEXT NOT NULL,
                name       TEXT NOT NULL,
                scryfall_id TEXT NOT NULL,
                image_url  TEXT NOT NULL,
                full_hash  INTEGER NOT NULL,
                art_hash   INTEGER NOT NULL,
                layout     BLOB NOT NULL,
                border     INTEGER NOT NULL,
                version    INTEGER NOT NULL,
                PRIMARY KEY (set_code, name));
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveRatings(string setCode, string format, IReadOnlyList<CardRating> ratings, DateTime fetchedUtc)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var del = c.CreateCommand())
        {
            del.CommandText = "DELETE FROM ratings WHERE set_code = $s AND format = $f";
            del.Parameters.AddWithValue("$s", setCode);
            del.Parameters.AddWithValue("$f", format);
            del.ExecuteNonQuery();
        }
        using (var ins = c.CreateCommand())
        {
            ins.CommandText = """
                INSERT OR REPLACE INTO ratings (set_code, format, name, color, rarity, gih_wr, gih_games, image_url)
                VALUES ($s, $f, $n, $c, $r, $w, $g, $u)
                """;
            var pS = ins.Parameters.Add("$s", SqliteType.Text);
            var pF = ins.Parameters.Add("$f", SqliteType.Text);
            var pN = ins.Parameters.Add("$n", SqliteType.Text);
            var pC = ins.Parameters.Add("$c", SqliteType.Text);
            var pR = ins.Parameters.Add("$r", SqliteType.Text);
            var pW = ins.Parameters.Add("$w", SqliteType.Real);
            var pG = ins.Parameters.Add("$g", SqliteType.Integer);
            var pU = ins.Parameters.Add("$u", SqliteType.Text);
            foreach (var r in ratings)
            {
                pS.Value = setCode; pF.Value = format; pN.Value = r.Name; pC.Value = r.Color; pR.Value = r.Rarity;
                pW.Value = (object?)r.GihWinRate ?? DBNull.Value;
                pG.Value = r.GihGames;
                pU.Value = (object?)r.ImageUrl ?? DBNull.Value;
                ins.ExecuteNonQuery();
            }
        }
        using (var up = c.CreateCommand())
        {
            up.CommandText = "INSERT OR REPLACE INTO ratings_fetch (set_code, format, fetched_utc) VALUES ($s, $f, $t)";
            up.Parameters.AddWithValue("$s", setCode);
            up.Parameters.AddWithValue("$f", format);
            up.Parameters.AddWithValue("$t", fetchedUtc.ToString("O", CultureInfo.InvariantCulture));
            up.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public (IReadOnlyList<CardRating> Ratings, DateTime? FetchedUtc) LoadRatings(string setCode, string format)
    {
        using var c = Open();
        DateTime? fetched = null;
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT fetched_utc FROM ratings_fetch WHERE set_code = $s AND format = $f";
            q.Parameters.AddWithValue("$s", setCode);
            q.Parameters.AddWithValue("$f", format);
            if (q.ExecuteScalar() is string s)
                fetched = DateTime.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        var list = new List<CardRating>();
        using (var q = c.CreateCommand())
        {
            q.CommandText = "SELECT name, color, rarity, gih_wr, gih_games, image_url FROM ratings WHERE set_code = $s AND format = $f";
            q.Parameters.AddWithValue("$s", setCode);
            q.Parameters.AddWithValue("$f", format);
            using var r = q.ExecuteReader();
            while (r.Read())
                list.Add(new CardRating(r.GetString(0), r.GetString(1), r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetDouble(3), r.GetInt32(4), r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return (list, fetched);
    }

    public void SaveFingerprint(string setCode, StoredFingerprint f)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO fingerprints (set_code, name, scryfall_id, image_url, full_hash, art_hash, layout, border, version)
            VALUES ($s, $n, $i, $u, $fh, $ah, $l, $b, $v)
            """;
        cmd.Parameters.AddWithValue("$s", setCode);
        cmd.Parameters.AddWithValue("$n", f.Name);
        cmd.Parameters.AddWithValue("$i", f.ScryfallId);
        cmd.Parameters.AddWithValue("$u", f.ImageUrl);
        cmd.Parameters.AddWithValue("$fh", unchecked((long)f.Fingerprint.FullHash));
        cmd.Parameters.AddWithValue("$ah", unchecked((long)f.Fingerprint.ArtHash));
        var bytes = new byte[f.Fingerprint.Layout.Length * sizeof(float)];
        Buffer.BlockCopy(f.Fingerprint.Layout, 0, bytes, 0, bytes.Length);
        cmd.Parameters.AddWithValue("$l", bytes);
        cmd.Parameters.AddWithValue("$b", (int)f.Fingerprint.Border);
        cmd.Parameters.AddWithValue("$v", FingerprintVersion);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Fingerprints for a set computed with the current algorithm version, keyed by <see cref="CardRating.NameKey"/>.</summary>
    public Dictionary<string, StoredFingerprint> LoadFingerprints(string setCode)
    {
        using var c = Open();
        using var q = c.CreateCommand();
        q.CommandText = "SELECT name, scryfall_id, image_url, full_hash, art_hash, layout, border FROM fingerprints WHERE set_code = $s AND version = $v";
        q.Parameters.AddWithValue("$s", setCode);
        q.Parameters.AddWithValue("$v", FingerprintVersion);
        var result = new Dictionary<string, StoredFingerprint>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            var bytes = (byte[])r.GetValue(5);
            var layout = new float[bytes.Length / sizeof(float)];
            Buffer.BlockCopy(bytes, 0, layout, 0, bytes.Length);
            var fp = new CardFingerprint(unchecked((ulong)r.GetInt64(3)), unchecked((ulong)r.GetInt64(4)), layout, (byte)r.GetInt32(6));
            var name = r.GetString(0);
            result[CardRating.NameKey(name)] = new StoredFingerprint(name, r.GetString(1), r.GetString(2), fp);
        }
        return result;
    }
}
