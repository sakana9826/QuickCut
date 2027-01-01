using System.IO;

namespace QuickCut.Core.Models;

public sealed class AppSettings
{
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
    /// <summary>从哪个浏览器读取 Cookie（留空 = 不使用）：edge / chrome / firefox / brave / quickcut-chrome。</summary>
    public string CookieBrowser { get; set; } = "";
    /// <summary>Netscape 格式的 Cookie 文件路径（留空 = 不使用）。</summary>
    public string CookieFile { get; set; } = "";
    /// <summary>可选的网络代理（如 http://127.0.0.1:7890；留空 = 使用系统/环境变量代理）。</summary>
    public string ProxyUrl { get; set; } = "";
    /// <summary>仅音频模式默认输出格式：original（原始最佳音频，默认）/ mp3 / m4a / wav。</summary>
    public string AudioFormat { get; set; } = AudioFormats.Original;

    // ---- 界面 ----
    /// <summary>左侧边栏是否收起（记住上次状态）。</summary>
    public bool SidebarCollapsed { get; set; }
    /// <summary>跳过所有二次确认弹窗，直接执行对应操作（可在弹窗内单独开启「本次运行期间不再弹出」）。</summary>
    public bool SkipConfirmDialogs { get; set; }
    /// <summary>粗剪页播完一条视频后的行为：once（播放一次，默认）/ loop-one（单条循环）/ next（顺序播放下一条）。</summary>
    public string PlaybackEndMode { get; set; } = PlaybackEndModes.Once;

    public AppSettings Clone() => new()
    {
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
        ProxyUrl = ProxyUrl,
        AudioFormat = AudioFormat,
        SidebarCollapsed = SidebarCollapsed,
        SkipConfirmDialogs = SkipConfirmDialogs,
        PlaybackEndMode = PlaybackEndMode
    };
}

/// <summary>粗剪页播完当前视频后的行为。</summary>
public static class PlaybackEndModes
{
    /// <summary>播放一次：播完停止在当前画面（默认）。</summary>
    public const string Once = "once";
    /// <summary>单条循环：播完自动从头重播当前视频。</summary>
    public const string LoopOne = "loop-one";
    /// <summary>顺序播放：播完自动播放下一条视频。</summary>
    public const string Next = "next";

    public static string Normalize(string? mode)
    {
        var key = (mode ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            LoopOne => LoopOne,
            Next => Next,
            _ => Once
        };
    }
}

public static class CookieBrowsers
{
    /// <summary>QuickCut 独立 Chrome 配置：非默认 user-data-dir 不启用 App-Bound Encryption，Cookie 可用 v10 DPAPI 解密。</summary>
    public const string QuickCutChrome = "quickcut-chrome";

    public static readonly IReadOnlyList<(string Id, string Title)> All = new[]
    {
        ("", "不使用浏览器 Cookie"),
        ("edge", "Microsoft Edge"),
        ("chrome", "Google Chrome"),
        ("firefox", "Mozilla Firefox"),
        ("brave", "Brave"),
        (QuickCutChrome, "QuickCut 专用 Chrome（登录窗口）")
    };

    public static string Normalize(string? id)
    {
        var key = (id ?? "").Trim().ToLowerInvariant();
        return All.Any(b => b.Id == key) ? key : "";
    }

    /// <summary>QuickCut 专用 Chrome 的用户数据目录（与日常 Chrome 完全隔离）。</summary>
    public static string QuickCutChromeProfileDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickCut", "BrowserCookieProfile");

    /// <summary>传给 yt-dlp --cookies-from-browser 的浏览器规格（chrome:&lt;profile&gt;\Default）。</summary>
    public static string QuickCutChromeBrowserSpec => "chrome:" + Path.Combine(QuickCutChromeProfileDirectory, "Default");

    public static string ResolveYtDlpSpec(string? id)
    {
        var key = Normalize(id);
        return key == QuickCutChrome ? QuickCutChromeBrowserSpec : key;
    }
}

/// <summary>在线「仅音频模式」的音频格式选项。</summary>
public static class AudioFormats
{
    public const string Original = "original";
    public const string Mp3 = "mp3";
    public const string M4a = "m4a";
    public const string Wav = "wav";

    public static readonly IReadOnlyList<(string Id, string Title)> All = new[]
    {
        (Original, "原始最佳音频（保留原编码，推荐）"),
        (Mp3, "MP3"),
        (M4a, "M4A"),
        (Wav, "WAV")
    };

    public static string Normalize(string? id)
    {
        var key = (id ?? "").Trim().ToLowerInvariant();
        return key switch
        {
            Mp3 => Mp3,
            M4a => M4a,
            Wav => Wav,
            _ => Original
        };
    }

    public static string Title(string? id)
    {
        var key = Normalize(id);
        foreach (var (k, t) in All) if (k == key) return t;
        return "原始最佳音频";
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
