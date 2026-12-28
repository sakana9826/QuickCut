namespace QuickCut.Core.OnlineMedia.Models;

/// <summary>在线视频平台（识别仅基于链接域名，实际解析由 yt-dlp 完成）。</summary>
public enum OnlinePlatform
{
    Unknown = 0,
    YouTube = 1,
    Bilibili = 2,
    Xiaohongshu = 3,
    Douyin = 4,
    TikTok = 5
}

/// <summary>下载任务状态（持久化到 SQLite）。</summary>
public enum DownloadStatus
{
    /// <summary>已解析，等待下载。</summary>
    Ready = 0,
    /// <summary>正在下载（或合并）；若程序意外退出，重启后会恢复为 Failed 并提示重试。</summary>
    Downloading = 1,
    /// <summary>下载并校验完成，文件在缓存目录中。</summary>
    Completed = 2,
    /// <summary>失败（保留任务与可理解的原因，可重试）。</summary>
    Failed = 3,
    /// <summary>用户取消（保留未完成的临时文件，重试时可断点续传）。</summary>
    Cancelled = 4
}

public enum OnlineErrorKind
{
    Unknown = 0,
    InvalidUrl,
    UnsupportedPlatform,
    UnsupportedContent,
    LoginRequired,
    CookiesRequired,
    PrivateVideo,
    Deleted,
    GeoRestricted,
    RateLimited,
    AccessDenied,
    Network,
    DiskFull,
    MergeFailed,
    NoFormats,
    ToolMissing,
    PlaylistNotSupported,
    LiveNotSupported,
    ContentBlocked
}

public static class OnlinePlatformExtensions
{
    public static string ToDisplayName(this OnlinePlatform platform) => platform switch
    {
        OnlinePlatform.YouTube => "YouTube",
        OnlinePlatform.Bilibili => "Bilibili",
        OnlinePlatform.Xiaohongshu => "小红书",
        OnlinePlatform.Douyin => "抖音",
        OnlinePlatform.TikTok => "TikTok",
        _ => "未知平台"
    };

    public static string ToKey(this OnlinePlatform platform) => platform switch
    {
        OnlinePlatform.YouTube => "youtube",
        OnlinePlatform.Bilibili => "bilibili",
        OnlinePlatform.Xiaohongshu => "xiaohongshu",
        OnlinePlatform.Douyin => "douyin",
        OnlinePlatform.TikTok => "tiktok",
        _ => "unknown"
    };

    public static OnlinePlatform ParseKey(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "youtube" => OnlinePlatform.YouTube,
        "bilibili" => OnlinePlatform.Bilibili,
        "xiaohongshu" => OnlinePlatform.Xiaohongshu,
        "douyin" => OnlinePlatform.Douyin,
        "tiktok" => OnlinePlatform.TikTok,
        _ => OnlinePlatform.Unknown
    };
}

public static class OnlinePlatforms
{
    public static readonly IReadOnlyList<OnlinePlatform> Supported = new[]
    {
        OnlinePlatform.YouTube,
        OnlinePlatform.Bilibili,
        OnlinePlatform.Xiaohongshu,
        OnlinePlatform.Douyin,
        OnlinePlatform.TikTok
    };

    public const string SupportedListText = "YouTube、Bilibili、小红书、抖音、TikTok";

    public static string SupportedListShort => "YouTube / Bilibili / 小红书 / 抖音 / TikTok";
}

public static class DownloadStatusExtensions
{
    public static string ToDisplayText(this DownloadStatus status) => status switch
    {
        DownloadStatus.Ready => "待下载",
        DownloadStatus.Downloading => "正在下载",
        DownloadStatus.Completed => "已下载",
        DownloadStatus.Failed => "下载失败",
        DownloadStatus.Cancelled => "已取消",
        _ => "未知"
    };
}
