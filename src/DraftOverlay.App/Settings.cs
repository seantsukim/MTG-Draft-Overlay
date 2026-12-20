using System.IO;
using System.Text.Json;
using DraftOverlay.Core.Data;

namespace DraftOverlay.App;

/// <summary>Choices remembered between runs. Deck colours are not: last draft's colours would skew the next one.</summary>
internal sealed record Settings(string? SetCode = null, string? Format = null, string? Screen = null)
{
    private static string FilePath => Path.Combine(CardDatabase.DefaultFolder, "settings.json");

    public static Settings Load()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new Settings(); }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only a convenience
    }
}
