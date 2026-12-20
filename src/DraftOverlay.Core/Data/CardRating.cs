namespace DraftOverlay.Core.Data;

/// <summary>17Lands-style letter grades, ordered worst to best so they compare naturally.</summary>
public enum LetterGrade { F, DMinus, D, DPlus, CMinus, C, CPlus, BMinus, B, BPlus, AMinus, A, APlus }

/// <summary>
/// One card's 17Lands games-in-hand record for a set, format and choice of deck colours.
/// <see cref="GihWinRate"/> is a fraction (0.583 = 58.3%) and, like <see cref="Grade"/>, is null when there are too
/// few games to show (17Lands hides fewer than 500) or the card is a basic land.
/// </summary>
public sealed record CardRating(string Name, long GihGames, long GihWins)
{
    public LetterGrade? Grade { get; init; }
    public double? GihWinRate { get; init; }

    /// <summary>Key used to join 17Lands names with Scryfall names: front face only, lower case, letters and digits.</summary>
    public string Key => NameKey(Name);

    public static string NameKey(string name)
    {
        int split = name.IndexOf("//", StringComparison.Ordinal);
        var front = split >= 0 ? name[..split] : name;
        var key = new System.Text.StringBuilder(front.Length);
        foreach (char c in front.Normalize(System.Text.NormalizationForm.FormD))
            if (char.IsLetterOrDigit(c)) key.Append(char.ToLowerInvariant(c));
        return key.ToString();
    }

    public static bool IsBasicLand(string name) => NameKey(name) is "plains" or "island" or "swamp" or "mountain" or "forest"
        or "wastes" or "snowcoveredplains" or "snowcoveredisland" or "snowcoveredswamp" or "snowcoveredmountain" or "snowcoveredforest";
}

/// <summary>Simple RGB colour so the core library does not depend on System.Drawing.</summary>
public readonly record struct Rgb(byte R, byte G, byte B);

public static class Grades
{
    public static string ToDisplay(this LetterGrade g) => g switch
    {
        LetterGrade.APlus => "A+", LetterGrade.A => "A", LetterGrade.AMinus => "A-",
        LetterGrade.BPlus => "B+", LetterGrade.B => "B", LetterGrade.BMinus => "B-",
        LetterGrade.CPlus => "C+", LetterGrade.C => "C", LetterGrade.CMinus => "C-",
        LetterGrade.DPlus => "D+", LetterGrade.D => "D", LetterGrade.DMinus => "D-",
        _ => "F",
    };

    /// <summary>Colour coding: A greens, B yellow-greens, C yellows, D oranges, F red.</summary>
    public static Rgb ToColor(this LetterGrade g) => g switch
    {
        LetterGrade.APlus => new(0, 200, 83),
        LetterGrade.A => new(46, 204, 64),
        LetterGrade.AMinus => new(102, 212, 64),
        LetterGrade.BPlus => new(150, 215, 60),
        LetterGrade.B => new(180, 220, 60),
        LetterGrade.BMinus => new(205, 220, 57),
        LetterGrade.CPlus => new(240, 220, 50),
        LetterGrade.C => new(255, 200, 40),
        LetterGrade.CMinus => new(255, 175, 40),
        LetterGrade.DPlus => new(255, 145, 40),
        LetterGrade.D => new(255, 115, 40),
        LetterGrade.DMinus => new(250, 85, 40),
        _ => new(230, 40, 40),
    };

    public static readonly Rgb NoData = new(170, 170, 170);
    public static readonly Rgb Unidentified = new(255, 140, 0);
}

/// <summary>
/// Letter grades the way the notes on the 17Lands Card Data page describe them: the average GIH WR of the rated cards
/// is the middle of a C, and every 0.33 standard deviations above or below is one step (C, C+, B-, B, ... A+ / C-, D+,
/// ... F). Only cards with at least <see cref="MinGames"/> games in hand are rated; basic lands are never rated.
/// </summary>
public sealed class GradeCalculator
{
    public int MinGames { get; init; } = 500;
    public double Step { get; init; } = 0.33;

    /// <summary>O(N): one pass for the mean, one for the deviation, one to grade.</summary>
    public IReadOnlyList<CardRating> Apply(IReadOnlyList<CardRating> cards)
    {
        var rates = cards.Where(IsRated).Select(c => (double)c.GihWins / c.GihGames).ToList();
        double mean = rates.Count > 0 ? rates.Average() : 0;
        double sd = rates.Count > 1 ? Math.Sqrt(rates.Average(r => (r - mean) * (r - mean))) : 0;
        return cards.Select(c =>
        {
            if (!IsRated(c)) return c with { Grade = null, GihWinRate = null };
            double rate = (double)c.GihWins / c.GihGames;
            return c with { GihWinRate = rate, Grade = GradeFor(rate, mean, sd) };
        }).ToList();
    }

    public LetterGrade GradeFor(double rate, double mean, double sd)
    {
        if (sd <= 0) return LetterGrade.C;
        int steps = (int)Math.Floor((rate - mean) / sd / Step + 0.5);
        return (LetterGrade)Math.Clamp((int)LetterGrade.C + steps, (int)LetterGrade.F, (int)LetterGrade.APlus);
    }

    private bool IsRated(CardRating c) => c.GihGames >= MinGames && !CardRating.IsBasicLand(c.Name);
}
