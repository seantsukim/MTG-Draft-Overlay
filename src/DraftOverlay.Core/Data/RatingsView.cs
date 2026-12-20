namespace DraftOverlay.Core.Data;

/// <summary>A rating as shown on a card. <see cref="FromAllDecks"/> marks a number that is not specific to the chosen colours.</summary>
public sealed record ShownRating(CardRating Rating, bool FromAllDecks);

/// <summary>
/// The numbers to show for one choice of deck colours. Built by summing stored counts (no download, O(cards x 32)),
/// so the choice can change while the overlay runs.
/// </summary>
public sealed class RatingsView
{
    /// <summary>With fewer graded cards than this among the chosen decks, every card falls back to all decks.</summary>
    public const int FewestGradedCards = 10;

    private readonly Dictionary<string, ShownRating> _byKey;

    public DeckColors Colors { get; }
    public long Games { get; }
    public double? DeckWinRate { get; }
    public bool TooFewGames { get; }
    public int GradedCards { get; }

    private RatingsView(DeckColors colors, long games, long wins, bool tooFew, Dictionary<string, ShownRating> byKey)
    {
        (Colors, Games, TooFewGames, _byKey) = (colors, games, tooFew, byKey);
        DeckWinRate = games == 0 ? null : (double)wins / games;
        GradedCards = byKey.Values.Count(r => r.Rating.Grade is not null);
    }

    public static RatingsView Empty { get; } = new(DeckColors.None, 0, 0, false, new());

    public ShownRating? For(string name) => _byKey.GetValueOrDefault(CardRating.NameKey(name));

    public IEnumerable<ShownRating> All => _byKey.Values;

    public static RatingsView Build(GameTotals totals, DeckColors colors, GradeCalculator? grades = null)
    {
        var overall = ByKey(totals.Ratings(DeckColors.None, grades));
        var chosen = colors == DeckColors.None ? overall : ByKey(totals.Ratings(colors, grades));
        bool tooFew = colors != DeckColors.None && chosen.Values.Count(r => r.Grade is not null) < FewestGradedCards;
        var shown = new Dictionary<string, ShownRating>(overall.Count);
        foreach (var (key, all) in overall)
        {
            var deck = chosen.GetValueOrDefault(key) ?? all;
            // A rare card often has too few games in one colour pair; its all-decks number is better than none, marked as such.
            bool fallBack = colors != DeckColors.None && (tooFew || deck.Grade is null) && all.Grade is not null;
            shown[key] = new ShownRating(fallBack ? all : deck, fallBack);
        }
        var (games, wins) = totals.Record(colors);
        return new RatingsView(colors, games, wins, tooFew, shown);
    }

    private static Dictionary<string, CardRating> ByKey(IEnumerable<CardRating> ratings)
    {
        var d = new Dictionary<string, CardRating>();
        foreach (var r in ratings) d.TryAdd(r.Key, r);
        return d;
    }
}
