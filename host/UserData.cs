using System.Text.Json;

namespace NostromoInfoPanel;

internal sealed record DiscordSettings(string ClientId, string[] VoiceChannels);
internal sealed record DisplaySettings(int Brightness = 100, int GameBrightness = 10, bool DimForGames = true); // brightness is 0-100
internal sealed record Settings(DiscordSettings? Discord = null, DisplaySettings? Display = null);

/// <summary>Per-user settings and sign-ins, kept outside the project folder.</summary>
internal static class UserData
{
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nostromo-info-panel");

    private static readonly string SettingsFile = Path.Combine(Folder, "settings.json");
    private static readonly JsonSerializerOptions Format = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Settings Load() =>
        File.Exists(SettingsFile) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsFile), Format) ?? new() : new();

    public static void Save(Settings settings)
    {
        Directory.CreateDirectory(Folder);
        var draft = SettingsFile + ".tmp";
        File.WriteAllText(draft, JsonSerializer.Serialize(settings, Format));
        File.Move(draft, SettingsFile, overwrite: true); // never leaves a half-written file
    }
}
