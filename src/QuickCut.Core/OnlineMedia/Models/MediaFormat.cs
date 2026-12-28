using System.Text.Json.Serialization;

namespace QuickCut.Core.OnlineMedia.Models;

/// <summary>
/// 一个可选的清晰度/格式档位。解析阶段由 yt-dlp 返回的 formats 列表归纳而来，
/// <see cref="Id"/> 即传给 yt-dlp <c>-f</c> 的选择器（如 <c>137+140/best</c>）。
/// </summary>
public sealed class MediaFormat
{
    /// <summary>yt-dlp 格式选择器（可为 <c>vid+aid/best</c> 形式）。</summary>
    public string Id { get; set; } = "best";

    /// <summary>原始 yt-dlp format_id（如 <c>137+140</c>），仅用于显示/日志。</summary>
    public string FormatId { get; set; } = "";

    /// <summary>面向用户的标签，例如「1080p · 30fps · H.264 · MP4 · 约 85 MB」。</summary>
    public string Label { get; set; } = "";

    public int Width { get; set; }
    public int Height { get; set; }
    public double? Fps { get; set; }

    /// <summary>合并后预计的容器扩展名（mp4 / mkv / webm …）。</summary>
    public string Extension { get; set; } = "mp4";

    /// <summary>视频编码的友好名称（H.264 / HEVC / AV1 / VP9 …）。</summary>
    public string VideoCodec { get; set; } = "";

    public string AudioCodec { get; set; } = "";

    public long? EstimatedSizeBytes { get; set; }

    /// <summary>是否为「最佳可用画质」（列表第一项）。</summary>
    public bool IsBest { get; set; }

    [JsonIgnore]
    public string ResolutionText => Height > 0
        ? (Width > 0 ? $"{Width}×{Height}" : $"{Height}p")
        : "";

    [JsonIgnore]
    public string SizeText => EstimatedSizeBytes is > 0 ? FormatBytes(EstimatedSizeBytes.Value) : "";

    public override string ToString() => Label;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.#} MB";
        return $"{mb / 1024.0:0.##} GB";
    }

    public static string FormatSpeed(double? bytesPerSecond)
    {
        if (bytesPerSecond is null || bytesPerSecond.Value <= 0 || double.IsNaN(bytesPerSecond.Value) || double.IsInfinity(bytesPerSecond.Value)) return "";
        return FormatBytes((long)bytesPerSecond.Value) + "/s";
    }

    public static string FormatDuration(long totalSeconds)
    {
        if (totalSeconds < 0) totalSeconds = 0;
        var ts = TimeSpan.FromSeconds(totalSeconds);
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}:{ts.Minutes:00}:{ts.Seconds:00}" : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }
}
