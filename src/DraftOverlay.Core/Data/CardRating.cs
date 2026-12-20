namespace DraftOverlay.Core.Data;

/// <summary>17Lands-style letter grades, ordered worst to best so they compare naturally.</summary>
public enum LetterGrade { F, DMinus, D, DPlus, CMinus, C, CPlus, BMinus, B, BPlus, AMinus, A, APlus }

/// <summary>One card's 17Lands data for a set and format. <see cref="GihWinRate"/> is a fraction (0.583 = 58.3%).</summary>
public sealed record CardRating(
    string Name,
    string Color,
    string Rarity,
    double? GihWinRate,
    int GihGames,
    string? ImageUrl = null)
{
    public LetterGrade? Grade { get; init; }

    /// <summary>Key used to join 17Lands names with Scryfall names: front face only, case-insensitive.</summary>
    public string Key => NameKey(Name);

    public static string NameKey(string name)
    {
        int split = name.IndexOf("//", StringComparison.Ordinal);
        var front = split >= 0 ? name[..split] : name;
        return front.Trim().ToLowerInvariant();
    }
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
/// Assigns letter grades from GIH win rate. 17Lands does not publish its grading formula, so this uses the common
/// community approach: grade by how many standard deviations a card's GIH WR is from the set mean, counting only
/// cards with enough games to be meaningful. Band edges are configurable.
/// </summary>
public sealed class GradeCalculator
{
    public int MinGames { get; init; } = 200;

    /// <summary>Lower z-score bound for each grade, best first. Anything below the last bound is F.</summary>
    public IReadOnlyList<(LetterGrade Grade, double MinZ)> Bands { get; init; } =
    [
        (LetterGrade.APlus, 2.00), (LetterGrade.A, 1.67), (LetterGrade.AMinus, 1.33),
        (LetterGrade.BPlus, 1.00), (LetterGrade.B, 0.67), (LetterGrade.BMinus, 0.33),
        (LetterGrade.CPlus, 0.00), (LetterGrade.C, -0.33), (LetterGrade.CMinus, -0.67),
        (LetterGrade.DPlus, -1.00), (LetterGrade.D, -1.33), (LetterGrade.DMinus, -1.67),
    ];

    /// <summary>O(N): one pass for mean, one for variance, one to grade.</summary>
    public IReadOnlyList<CardRating> Apply(IReadOnlyList<CardRating> ratings)
    {
        var eligible = ratings.Where(IsEligible).Select(r => r.GihWinRate!.Value).ToList();
        if (eligible.Count < 2) return ratings.Select(r => r with { Grade = null }).ToList();
        double mean = eligible.Average();
        double sd = Math.Sqrt(eligible.Sum(v => (v - mean) * (v - mean)) / (eligible.Count - 1));
        if (sd < 1e-9) sd = 1e-9;
        return ratings.Select(r => r with { Grade = IsEligible(r) ? GradeFor((r.GihWinRate!.Value - mean) / sd) : null }).ToList();
    }

    public LetterGrade GradeFor(double z)
    {
        foreach (var (grade, minZ) in Bands)
            if (z >= minZ) return grade;
        return LetterGrade.F;
    }

    private bool IsEligible(CardRating r) => r.GihWinRate is > 0 && r.GihGames >= MinGames;
}
