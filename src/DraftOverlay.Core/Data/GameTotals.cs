namespace DraftOverlay.Core.Data;

/// <summary>
/// Games-in-hand counts for every card of a set, kept separately for each of the 32 deck-colour combinations, so any
/// colour choice is answered by summing stored counts: no new download. Memory is O(cards x 32).
/// </summary>
public sealed class GameTotals
{
    private const int Decks = DeckColorsExtensions.Combinations;
    private readonly long[] _inHand, _wonInHand;
    private readonly long[] _games = new long[Decks], _wins = new long[Decks];

    public IReadOnlyList<string> Names { get; }

    public GameTotals(IReadOnlyList<string> names)
    {
        Names = names;
        _inHand = new long[Decks * names.Count];
        _wonInHand = new long[Decks * names.Count];
    }

    public void AddGame(DeckColors deck, bool won)
    {
        _games[(int)deck]++;
        if (won) _wins[(int)deck]++;
    }

    public void AddGames(DeckColors deck, long games, long wins)
    {
        _games[(int)deck] += games;
        _wins[(int)deck] += wins;
    }

    public void AddInHand(DeckColors deck, int card, long copies, long wonCopies)
    {
        int i = (int)deck * Names.Count + card;
        _inHand[i] += copies;
        _wonInHand[i] += wonCopies;
    }

    public long TotalGames => _games.Sum();

    /// <summary>Games and wins of the decks a colour choice stands for.</summary>
    public (long Games, long Wins) Record(DeckColors choice)
    {
        long g = 0, w = 0;
        for (int d = 0; d < Decks; d++)
            if (choice.Includes((DeckColors)d)) { g += _games[d]; w += _wins[d]; }
        return (g, w);
    }

    /// <summary>Per-card GIH games and wins among the chosen decks, graded among those decks only (as 17Lands does).</summary>
    public IReadOnlyList<CardRating> Ratings(DeckColors choice, GradeCalculator? grades = null)
    {
        var decks = Enumerable.Range(0, Decks).Where(d => choice.Includes((DeckColors)d)).ToArray();
        var list = new List<CardRating>(Names.Count);
        for (int c = 0; c < Names.Count; c++)
        {
            long g = 0, w = 0;
            foreach (int d in decks) { g += _inHand[d * Names.Count + c]; w += _wonInHand[d * Names.Count + c]; }
            list.Add(new CardRating(Names[c], g, w));
        }
        return (grades ?? new GradeCalculator()).Apply(list);
    }

    public IEnumerable<(DeckColors Deck, long Games, long Wins)> EachDeck()
    {
        for (int d = 0; d < Decks; d++)
            if (_games[d] > 0) yield return ((DeckColors)d, _games[d], _wins[d]);
    }

    public IEnumerable<(int Card, DeckColors Deck, long Copies, long Wins)> EachCount()
    {
        for (int i = 0; i < _inHand.Length; i++)
            if (_inHand[i] > 0) yield return (i % Names.Count, (DeckColors)(i / Names.Count), _inHand[i], _wonInHand[i]);
    }
}
