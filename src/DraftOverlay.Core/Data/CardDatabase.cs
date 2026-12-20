using System.Globalization;
using DraftOverlay.Core.Imaging;
using Microsoft.Data.Sqlite;

namespace DraftOverlay.Core.Data;

public sealed record StoredFingerprint(string Name, string ScryfallId, string ImageUrl, CardFingerprint Fingerprint);

/// <summary>Cached 17Lands totals for a set and format, with the file version they came from.</summary>
public sealed record StoredTotals(GameTotals Totals, string? Version, DateTimeOffset? Published, DateTime CheckedUtc);

/// <summary>
/// Local SQLite cache, one row per card (and per card and deck colours for game counts): O(N) storage. Keeps the
/// 17Lands game counts and Scryfall fingerprints between runs, so each file and picture is downloaded once and the
/// overlay still works when a site is down.
/// </summary>
public sealed class CardDatabase
{
    /// <summary>Bump when the fingerprint algorithm changes so stale fingerprints are recomputed.</summary>
    public const int FingerprintVersion = 3;

    private readonly string _connectionString;

    public CardDatabase(string connectionString)
    {
        _connectionString = connectionString;
        EnsureCreated();
    }

    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MtgDraftOverlay");

    public static CardDatabase OpenDefault()
    {
        Directory.CreateDirectory(DefaultFolder);
        return new CardDatabase($"Data Source={Path.Combine(DefaultFolder, "cards.db")}");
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
        Exec(c, """
            DROP TABLE IF EXISTS ratings;
            DROP TABLE IF EXISTS ratings_fetch;
            CREATE TABLE IF NOT EXISTS game_files (
                set_code TEXT NOT NULL, format TEXT NOT NULL, version TEXT, published TEXT, checked_utc TEXT NOT NULL,
                PRIMARY KEY (set_code, format));
            CREATE TABLE IF NOT EXISTS game_cards (
                set_code TEXT NOT NULL, format TEXT NOT NULL, idx INTEGER NOT NULL, name TEXT NOT NULL,
                PRIMARY KEY (set_code, format, idx));
            CREATE TABLE IF NOT EXISTS game_counts (
                set_code TEXT NOT NULL, format TEXT NOT NULL, idx INTEGER NOT NULL, deck INTEGER NOT NULL,
                copies INTEGER NOT NULL, wins INTEGER NOT NULL,
                PRIMARY KEY (set_code, format, idx, deck));
            CREATE TABLE IF NOT EXISTS game_decks (
                set_code TEXT NOT NULL, format TEXT NOT NULL, deck INTEGER NOT NULL, games INTEGER NOT NULL, wins INTEGER NOT NULL,
                PRIMARY KEY (set_code, format, deck));
            CREATE TABLE IF NOT EXISTS fingerprints (
                set_code TEXT NOT NULL, name TEXT NOT NULL, scryfall_id TEXT NOT NULL, image_url TEXT NOT NULL,
                full_hash INTEGER NOT NULL, art_hash INTEGER NOT NULL, layout BLOB NOT NULL, border INTEGER NOT NULL,
                version INTEGER NOT NULL,
                PRIMARY KEY (set_code, name));
            """);
        // Databases from the first version have no art_color column.
        using var check = Cmd(c, "SELECT COUNT(*) FROM pragma_table_info('fingerprints') WHERE name = 'art_color'");
        if ((long)check.ExecuteScalar()! == 0) Exec(c, "ALTER TABLE fingerprints ADD COLUMN art_color BLOB");
    }

    public void SaveTotals(string setCode, string format, GameTotals totals, string? version, DateTimeOffset? published, DateTime checkedUtc)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var table in new[] { "game_cards", "game_counts", "game_decks" })
            Exec(c, $"DELETE FROM {table} WHERE set_code = $s AND format = $f", ("$s", setCode), ("$f", format));

        using (var ins = Cmd(c, "INSERT INTO game_cards (set_code, format, idx, name) VALUES ($s, $f, $i, $n)"))
        {
            var p = Params(ins, "$s", "$f", "$i", "$n");
            for (int i = 0; i < totals.Names.Count; i++)
            {
                (p[0].Value, p[1].Value, p[2].Value, p[3].Value) = (setCode, format, i, totals.Names[i]);
                ins.ExecuteNonQuery();
            }
        }
        using (var ins = Cmd(c, "INSERT INTO game_counts (set_code, format, idx, deck, copies, wins) VALUES ($s, $f, $i, $d, $c, $w)"))
        {
            var p = Params(ins, "$s", "$f", "$i", "$d", "$c", "$w");
            foreach (var (card, deck, copies, wins) in totals.EachCount())
            {
                (p[0].Value, p[1].Value, p[2].Value, p[3].Value, p[4].Value, p[5].Value) = (setCode, format, card, (int)deck, copies, wins);
                ins.ExecuteNonQuery();
            }
        }
        using (var ins = Cmd(c, "INSERT INTO game_decks (set_code, format, deck, games, wins) VALUES ($s, $f, $d, $g, $w)"))
        {
            var p = Params(ins, "$s", "$f", "$d", "$g", "$w");
            foreach (var (deck, games, wins) in totals.EachDeck())
            {
                (p[0].Value, p[1].Value, p[2].Value, p[3].Value, p[4].Value) = (setCode, format, (int)deck, games, wins);
                ins.ExecuteNonQuery();
            }
        }
        Exec(c, "INSERT OR REPLACE INTO game_files (set_code, format, version, published, checked_utc) VALUES ($s, $f, $v, $p, $t)",
            ("$s", setCode), ("$f", format), ("$v", (object?)version ?? DBNull.Value),
            ("$p", published is { } pub ? pub.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value),
            ("$t", checkedUtc.ToString("O", CultureInfo.InvariantCulture)));
        tx.Commit();
    }

    /// <summary>Records that the 17Lands file was checked and had not changed.</summary>
    public void TouchTotals(string setCode, string format, DateTime checkedUtc)
    {
        using var c = Open();
        Exec(c, "UPDATE game_files SET checked_utc = $t WHERE set_code = $s AND format = $f",
            ("$s", setCode), ("$f", format), ("$t", checkedUtc.ToString("O", CultureInfo.InvariantCulture)));
    }

    public StoredTotals? LoadTotals(string setCode, string format)
    {
        using var c = Open();
        string? version;
        DateTimeOffset? published;
        DateTime checkedUtc;
        using (var q = Cmd(c, "SELECT version, published, checked_utc FROM game_files WHERE set_code = $s AND format = $f", ("$s", setCode), ("$f", format)))
        using (var r = q.ExecuteReader())
        {
            if (!r.Read()) return null;
            version = r.IsDBNull(0) ? null : r.GetString(0);
            published = r.IsDBNull(1) ? null : DateTimeOffset.Parse(r.GetString(1), CultureInfo.InvariantCulture);
            checkedUtc = DateTime.Parse(r.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }
        var names = new List<string>();
        using (var q = Cmd(c, "SELECT name FROM game_cards WHERE set_code = $s AND format = $f ORDER BY idx", ("$s", setCode), ("$f", format)))
        using (var r = q.ExecuteReader())
            while (r.Read()) names.Add(r.GetString(0));
        if (names.Count == 0) return null;
        var totals = new GameTotals(names);
        using (var q = Cmd(c, "SELECT idx, deck, copies, wins FROM game_counts WHERE set_code = $s AND format = $f", ("$s", setCode), ("$f", format)))
        using (var r = q.ExecuteReader())
            while (r.Read()) totals.AddInHand((DeckColors)r.GetInt32(1), r.GetInt32(0), r.GetInt64(2), r.GetInt64(3));
        using (var q = Cmd(c, "SELECT deck, games, wins FROM game_decks WHERE set_code = $s AND format = $f", ("$s", setCode), ("$f", format)))
        using (var r = q.ExecuteReader())
            while (r.Read()) totals.AddGames((DeckColors)r.GetInt32(0), r.GetInt64(1), r.GetInt64(2));
        return new StoredTotals(totals, version, published, checkedUtc);
    }

    public void SaveFingerprint(string setCode, StoredFingerprint f)
    {
        using var c = Open();
        var fp = f.Fingerprint;
        Exec(c, """
            INSERT OR REPLACE INTO fingerprints (set_code, name, scryfall_id, image_url, full_hash, art_hash, layout, border, art_color, version)
            VALUES ($s, $n, $i, $u, $fh, $ah, $l, $b, $ac, $v)
            """,
            ("$s", setCode), ("$n", f.Name), ("$i", f.ScryfallId), ("$u", f.ImageUrl),
            ("$fh", unchecked((long)fp.FullHash)), ("$ah", unchecked((long)fp.ArtHash)),
            ("$l", ToBytes(fp.Layout)), ("$b", (int)fp.Border), ("$ac", ToBytes(fp.ArtColor)), ("$v", FingerprintVersion));
    }

    /// <summary>Fingerprints for a set computed with the current algorithm version, keyed by <see cref="CardRating.NameKey"/>.</summary>
    public Dictionary<string, StoredFingerprint> LoadFingerprints(string setCode)
    {
        using var c = Open();
        using var q = Cmd(c, """
            SELECT name, scryfall_id, image_url, full_hash, art_hash, layout, border, art_color
            FROM fingerprints WHERE set_code = $s AND version = $v
            """, ("$s", setCode), ("$v", FingerprintVersion));
        var result = new Dictionary<string, StoredFingerprint>();
        using var r = q.ExecuteReader();
        while (r.Read())
        {
            var fp = new CardFingerprint(unchecked((ulong)r.GetInt64(3)), unchecked((ulong)r.GetInt64(4)),
                ToFloats((byte[])r.GetValue(5)), (byte)r.GetInt32(6), ToFloats((byte[])r.GetValue(7)));
            var name = r.GetString(0);
            result[CardRating.NameKey(name)] = new StoredFingerprint(name, r.GetString(1), r.GetString(2), fp);
        }
        return result;
    }

    private static byte[] ToBytes(float[] v)
    {
        var b = new byte[v.Length * sizeof(float)];
        Buffer.BlockCopy(v, 0, b, 0, b.Length);
        return b;
    }

    private static float[] ToFloats(byte[] b)
    {
        var v = new float[b.Length / sizeof(float)];
        Buffer.BlockCopy(b, 0, v, 0, b.Length);
        return v;
    }

    private static SqliteParameter[] Params(SqliteCommand cmd, params string[] names) =>
        names.Select(n => cmd.Parameters.Add(new SqliteParameter { ParameterName = n })).ToArray(); // type follows the value

    private static SqliteCommand Cmd(SqliteConnection c, string sql, params (string, object)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        return cmd;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object)[] args)
    {
        using var cmd = Cmd(c, sql, args);
        cmd.ExecuteNonQuery();
    }
}
