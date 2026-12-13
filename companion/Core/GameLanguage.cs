using System.Text.Json;

namespace DiceyA11y.Core;

/// <summary>
/// The game's language before the game can be asked. The mod speaks before it is connected
/// ("Dicey Dungeons accessibility ready", "waiting for the game"), and those first lines came out
/// in English whatever the player had chosen: a French player reported that "the mod is only in
/// English" (2026-12). The choice is saved by the game in diceylanguage.json
/// ({"language":"fr","languageselected":"true"}) next to its other save files.
/// </summary>
public static class GameLanguage
{
    /// <summary>The saved language code, or null before the player has chosen one (the first-run language screen).</summary>
    public static string? FromSave()
    {
        foreach (var folder in SaveFolders())
        {
            try
            {
                var path = Path.Combine(folder, "diceylanguage.json");
                if (!File.Exists(path)) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                if (root.TryGetProperty("languageselected", out var chosen) && chosen.ValueKind == JsonValueKind.String && chosen.GetString() != "true") return null;
                if (root.TryGetProperty("language", out var language) && language.ValueKind == JsonValueKind.String)
                {
                    var code = language.GetString();
                    if (!string.IsNullOrWhiteSpace(code)) return code;
                }
            }
            catch { /* an unreadable save never silences the mod: English until the game answers */ }
        }
        return null;
    }

    private static IEnumerable<string> SaveFolders()
    {
        // Windows: %APPDATA%\Terry Cavanagh Games\diceydungeons (seen). macOS: Lime keeps the same
        // company and file names under Application Support (HYPOTHESIS, not seen on a Mac yet).
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        yield return Path.Combine(roaming, "Terry Cavanagh Games", "diceydungeons");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        yield return Path.Combine(home, "Library", "Application Support", "Terry Cavanagh Games", "diceydungeons");
    }
}
