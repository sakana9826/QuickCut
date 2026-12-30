using System.Text.Json;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public interface ISettingsService
{
    Task<AppSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
}

public sealed class SettingsService : ISettingsService
{
    private readonly IQuickCutRepository _repo;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true
    };

    public SettingsService(IQuickCutRepository repo) => _repo = repo;

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        var json = await _repo.GetSettingAsync(SettingKeys.AppSettings, ct);
        AppSettings settings;
        if (string.IsNullOrWhiteSpace(json))
        {
            settings = new AppSettings();
        }
        else
        {
            try
            {
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            }
            catch
            {
                settings = new AppSettings();
            }
        }
        Normalize(settings);
        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        Normalize(settings);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        await _repo.SetSettingAsync(SettingKeys.AppSettings, json, ct);
    }

    public static void Normalize(AppSettings s)
    {
        s.DefaultInputDirectory = PathSafety.NormalizeDirectory(s.DefaultInputDirectory ?? "");
        s.DefaultOutputDirectory = PathSafety.NormalizeDirectory(s.DefaultOutputDirectory ?? "");
        s.Theme = ThemeNames.Normalize(s.Theme);
        s.DefaultPlaybackSpeed = PlaybackSpeeds.Normalize(s.DefaultPlaybackSpeed);
        s.FfmpegPath = (s.FfmpegPath ?? "").Trim().Trim('"');
        s.FfprobePath = (s.FfprobePath ?? "").Trim().Trim('"');
        s.LastSelectedTagIds ??= new List<string>();
        if (string.IsNullOrWhiteSpace(s.DefaultTagPresetId)) s.DefaultTagPresetId = null;
        s.OnlineOutputDirectory = PathSafety.NormalizeDirectory(s.OnlineOutputDirectory ?? "");
        if (s.CacheMaxSizeMb < 0) s.CacheMaxSizeMb = 0;
        s.YtDlpPath = (s.YtDlpPath ?? "").Trim().Trim('"');
        s.CookieBrowser = CookieBrowsers.Normalize(s.CookieBrowser);
        s.CookieFile = (s.CookieFile ?? "").Trim().Trim('"');
        s.ProxyUrl = (s.ProxyUrl ?? "").Trim();
        s.AudioFormat = AudioFormats.Normalize(s.AudioFormat);
    }
}
