namespace QuickCut.Core.Models;

public sealed class AppSettings
{
    public string DefaultInputDirectory { get; set; } = "";
    public string DefaultOutputDirectory { get; set; } = "";
    public bool RecursiveScan { get; set; }
    public string? DefaultTagPresetId { get; set; }
    public double DefaultPlaybackSpeed { get; set; } = 1.0;
    public bool AutoSave { get; set; } = true;
    public string Theme { get; set; } = ThemeNames.Dark;
    public string FfmpegPath { get; set; } = "";
    public string FfprobePath { get; set; } = "";
    public List<string> LastSelectedTagIds { get; set; } = new();

    public AppSettings Clone() => new()
    {
        DefaultInputDirectory = DefaultInputDirectory,
        DefaultOutputDirectory = DefaultOutputDirectory,
        RecursiveScan = RecursiveScan,
        DefaultTagPresetId = DefaultTagPresetId,
        DefaultPlaybackSpeed = DefaultPlaybackSpeed,
        AutoSave = AutoSave,
        Theme = Theme,
        FfmpegPath = FfmpegPath,
        FfprobePath = FfprobePath,
        LastSelectedTagIds = new List<string>(LastSelectedTagIds)
    };
}

public static class ThemeNames
{
    public const string Dark = "Dark";
    public const string Midnight = "Midnight";

    public static readonly IReadOnlyList<(string Id, string Title)> All = new[]
    {
        (Dark, "深色（默认）"),
        (Midnight, "纯黑（OLED）")
    };

    public static string Normalize(string? theme) =>
        string.Equals(theme, Midnight, StringComparison.OrdinalIgnoreCase) ? Midnight : Dark;
}

public static class PlaybackSpeeds
{
    public static readonly IReadOnlyList<double> All = new[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

    public static double Normalize(double speed)
    {
        var match = All.FirstOrDefault(s => Math.Abs(s - speed) < 0.001);
        return match == 0 ? 1.0 : match;
    }
}

public static class SettingKeys
{
    public const string AppSettings = "app.settings";
}
