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

    // ---- 在线视频（可选模块）----
    /// <summary>在线视频片段统一导出的输出文件夹。</summary>
    public string OnlineOutputDirectory { get; set; } = "";
    /// <summary>下载缓存最大容量（MB，0 = 不限）。超过时只清理未被引用的缓存。</summary>
    public int CacheMaxSizeMb { get; set; } = 2048;
    /// <summary>yt-dlp 可执行文件路径（留空 = 自动查找：用户数据目录 → 随包 tools\yt-dlp → PATH）。</summary>
    public string YtDlpPath { get; set; } = "";
    /// <summary>从哪个浏览器读取 Cookie（留空 = 不使用）：edge / chrome / firefox / brave。</summary>
    public string CookieBrowser { get; set; } = "";
    /// <summary>Netscape 格式的 Cookie 文件路径（留空 = 不使用）。</summary>
    public string CookieFile { get; set; } = "";
    /// <summary>可选的网络代理（如 http://127.0.0.1:7890；留空 = 使用系统/环境变量代理）。</summary>
    public string ProxyUrl { get; set; } = "";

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
        LastSelectedTagIds = new List<string>(LastSelectedTagIds),
        OnlineOutputDirectory = OnlineOutputDirectory,
        CacheMaxSizeMb = CacheMaxSizeMb,
        YtDlpPath = YtDlpPath,
        CookieBrowser = CookieBrowser,
        CookieFile = CookieFile,
        ProxyUrl = ProxyUrl
    };
}

public static class CookieBrowsers
{
    public static readonly IReadOnlyList<(string Id, string Title)> All = new[]
    {
        ("", "不使用浏览器 Cookie"),
        ("edge", "Microsoft Edge"),
        ("chrome", "Google Chrome"),
        ("firefox", "Mozilla Firefox"),
        ("brave", "Brave")
    };

    public static string Normalize(string? id)
    {
        var key = (id ?? "").Trim().ToLowerInvariant();
        return All.Any(b => b.Id == key) ? key : "";
    }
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
