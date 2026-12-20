using System.Text;

namespace DraftOverlay.Core.Data;

/// <summary>
/// Streams a 17Lands public game-data CSV (one row per game; columns <c>won</c>, <c>main_colors</c> and, per card,
/// <c>opening_hand_X</c> and <c>drawn_X</c>) into <see cref="GameTotals"/>. A card counts once for every copy that was
/// in the opening hand or drawn later, which is 17Lands' "games in hand". Unpacked files reach several gigabytes, so
/// rows are parsed as raw bytes and never stored: one pass, O(rows x columns) time, O(cards) memory.
/// </summary>
public static class GameDataAggregator
{
    private const int Skip = -1, WonColumn = -2, ColorsColumn = -3;

    public static GameTotals Aggregate(Stream csv, IProgress<long>? rowsRead = null, CancellationToken ct = default)
    {
        var buffer = new byte[1 << 20];
        int filled = 0;
        int[]? kinds = null;
        GameTotals? totals = null;
        var counts = new List<(int Card, int Copies)>(64);
        long rows = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2); // a line longer than the buffer
            int read = csv.Read(buffer, filled, buffer.Length - filled);
            filled += read;
            bool end = read == 0;
            if (end && filled > 0 && buffer[filled - 1] != '\n')
            {
                if (filled == buffer.Length) Array.Resize(ref buffer, buffer.Length + 1);
                buffer[filled++] = (byte)'\n';
            }

            int start = 0;
            while (true)
            {
                int nl = buffer.AsSpan(start, filled - start).IndexOf((byte)'\n');
                if (nl < 0) break;
                var line = buffer.AsSpan(start, nl);
                start += nl + 1;
                if (!line.IsEmpty && line[^1] == '\r') line = line[..^1];
                if (line.IsEmpty) continue;
                if (kinds is null)
                {
                    (kinds, var names) = ParseHeader(Encoding.UTF8.GetString(line));
                    totals = new GameTotals(names);
                    continue;
                }
                var (deck, won) = ParseRow(line, kinds, counts);
                totals!.AddGame(deck, won);
                foreach (var (card, copies) in counts) totals.AddInHand(deck, card, copies, won ? copies : 0);
                if (++rows % 100_000 == 0) rowsRead?.Report(rows);
            }
            buffer.AsSpan(start, filled - start).CopyTo(buffer);
            filled -= start;
            if (end) break;
        }
        rowsRead?.Report(rows);
        return totals ?? throw new InvalidDataException("The 17Lands game file is empty.");
    }

    internal static (int[] Kinds, List<string> Names) ParseHeader(string header)
    {
        var names = new List<string>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var kinds = new List<int>();
        bool hasWon = false;
        foreach (var field in SplitCsv(header))
        {
            string? card = field.StartsWith("opening_hand_", StringComparison.Ordinal) ? field["opening_hand_".Length..]
                : field.StartsWith("drawn_", StringComparison.Ordinal) ? field["drawn_".Length..]
                : null;
            if (card is not null)
            {
                if (!index.TryGetValue(card, out int i)) { index[card] = i = names.Count; names.Add(card); }
                kinds.Add(i);
            }
            else if (field == "won") { kinds.Add(WonColumn); hasWon = true; }
            else kinds.Add(field == "main_colors" ? ColorsColumn : Skip);
        }
        if (!hasWon || names.Count == 0)
            throw new InvalidDataException("The 17Lands game file does not have the expected won / opening_hand_ / drawn_ columns.");
        return (kinds.ToArray(), names);
    }

    private static (DeckColors, bool) ParseRow(ReadOnlySpan<byte> line, int[] kinds, List<(int, int)> counts)
    {
        counts.Clear();
        var deck = DeckColors.None;
        bool won = false;
        int i = 0;
        for (int col = 0; col < kinds.Length && i <= line.Length; col++)
        {
            int kind = kinds[col];
            if (i < line.Length && line[i] == '"')
            {
                i = SkipQuoted(line, i); // quoted text fields are never ones we need
            }
            else if (kind >= 0)
            {
                int n = 0;
                for (; i < line.Length && line[i] is >= (byte)'0' and <= (byte)'9'; i++) n = n * 10 + line[i] - '0';
                if (n > 0) counts.Add((kind, n));
            }
            else if (kind == WonColumn)
            {
                won = i < line.Length && line[i] is (byte)'T' or (byte)'t' or (byte)'1';
            }
            else if (kind == ColorsColumn)
            {
                for (; i < line.Length && line[i] != ','; i++) deck |= DeckColorsExtensions.FromLetter((char)line[i]);
            }
            while (i < line.Length && line[i] != ',') i++;
            i++; // past the comma
        }
        return (deck, won);
    }

    private static int SkipQuoted(ReadOnlySpan<byte> line, int i)
    {
        for (i++; i < line.Length; i++)
        {
            if (line[i] != '"') continue;
            if (i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
            return i + 1;
        }
        return i;
    }

    internal static IEnumerable<string> SplitCsv(string line)
    {
        var field = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"') quoted = true;
            else if (c == ',') { yield return field.ToString(); field.Clear(); }
            else field.Append(c);
        }
        yield return field.ToString();
    }
}
