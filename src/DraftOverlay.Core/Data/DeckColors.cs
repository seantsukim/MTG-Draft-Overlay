using System.Numerics;

namespace DraftOverlay.Core.Data;

/// <summary>A deck's main colours, as 17Lands records them in the <c>main_colors</c> column ("WU", "BRG", ...).</summary>
[Flags]
public enum DeckColors : byte { None = 0, White = 1, Blue = 2, Black = 4, Red = 8, Green = 16 }

public static class DeckColorsExtensions
{
    /// <summary>Every subset of the five colours: 2^5.</summary>
    public const int Combinations = 32;

    public static readonly DeckColors[] All = [DeckColors.White, DeckColors.Blue, DeckColors.Black, DeckColors.Red, DeckColors.Green];

    public static DeckColors FromLetter(char c) => c switch
    {
        'W' => DeckColors.White, 'U' => DeckColors.Blue, 'B' => DeckColors.Black, 'R' => DeckColors.Red, 'G' => DeckColors.Green,
        _ => DeckColors.None,
    };

    public static DeckColors Parse(string letters)
    {
        var c = DeckColors.None;
        foreach (var ch in letters) c |= FromLetter(char.ToUpperInvariant(ch));
        return c;
    }

    public static int Count(this DeckColors c) => BitOperations.PopCount((uint)c);

    /// <summary>
    /// Which decks a choice stands for. Nothing chosen: all decks. One colour: every deck playing it (the second colour
    /// is still open early in a draft). Two or more: decks with exactly those main colours; splashes do not matter.
    /// </summary>
    public static bool Includes(this DeckColors choice, DeckColors deck) =>
        choice == DeckColors.None || (choice.Count() == 1 ? (deck & choice) != 0 : deck == choice);

    public static string Letters(this DeckColors c) =>
        string.Concat(All.Where(x => c.HasFlag(x)).Select(x => x switch
        {
            DeckColors.White => "W", DeckColors.Blue => "U", DeckColors.Black => "B", DeckColors.Red => "R", _ => "G",
        }));

    /// <summary>"All decks", "Decks with blue", "Blue-black decks".</summary>
    public static string Describe(this DeckColors c)
    {
        var names = All.Where(x => c.HasFlag(x)).Select(x => x.ToString().ToLowerInvariant()).ToList();
        if (names.Count == 0) return "All decks";
        if (names.Count == 1) return $"Decks with {names[0]}";
        var joined = string.Join("-", names);
        return char.ToUpperInvariant(joined[0]) + joined[1..] + " decks";
    }
}
