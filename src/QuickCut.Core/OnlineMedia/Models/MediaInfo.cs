namespace QuickCut.Core.OnlineMedia.Models;

/// <summary>yt-dlp 解析出的在线视频元数据。</summary>
public sealed class OnlineMediaInfo
{
    public string RemoteId { get; set; } = "";
    public OnlinePlatform Platform { get; set; }
    public string Extractor { get; set; } = "";
    public string WebPageUrl { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uploader { get; set; } = "";
    public long DurationMs { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? Description { get; set; }
    public bool IsLive { get; set; }

    /// <summary>可用清晰度，按画质从高到低排列；第一项为默认的「最佳画质」。</summary>
    public List<MediaFormat> Formats { get; set; } = new();

    public string PlatformLabel => Platform.ToDisplayName();
    public string DurationText => DurationMs > 0 ? MediaFormat.FormatDuration(DurationMs / 1000) : "";
}
