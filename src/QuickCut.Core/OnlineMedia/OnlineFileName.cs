using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.Services;

namespace QuickCut.Core.OnlineMedia;

/// <summary>在线下载文件的命名辅助：下载文件名取自视频标题（作为后续片段命名的「原视频名称」）。</summary>
public static class OnlineFileName
{
    public const int MaxTitleLength = 80;

    /// <summary>把视频标题清理成 Windows 合法文件名（不含扩展名）。</summary>
    public static string SanitizeBaseName(string? title, string? fallback)
    {
        var cleaned = FileNameService.SanitizeComponent(title?.Trim(), "");
        // 去掉换行/制表等（SanitizeComponent 已处理控制字符与连续空白），压缩过长标题
        if (cleaned.Length > MaxTitleLength) cleaned = cleaned[..MaxTitleLength].TrimEnd(' ', '.');
        if (cleaned.Length > 0) return cleaned;
        var fb = FileNameService.SanitizeComponent(fallback?.Trim(), "");
        return fb.Length > 0 ? fb : "在线视频";
    }

    /// <summary>把 yt-dlp 的扩展名规范化（如 "mp4" → ".mp4"）。</summary>
    public static string NormalizeExtension(string? ext)
    {
        var e = (ext ?? "").Trim().TrimStart('.').ToLowerInvariant();
        return e.Length == 0 ? ".mp4" : "." + e;
    }
}

public static class DownloadText
{
    /// <summary>下载状态的界面文案（结合进度、速度与剩余时间）。</summary>
    public static string DescribeStatus(DownloadTask task)
    {
        switch (task.Status)
        {
            case DownloadStatus.Ready:
                return "待下载";
            case DownloadStatus.Completed:
                return task.InQueue ? "已下载" : "已缓存";
            case DownloadStatus.Cancelled:
                return "已取消";
            case DownloadStatus.Failed:
                return "下载失败";
            case DownloadStatus.Downloading:
                if (!string.IsNullOrWhiteSpace(task.Phase) && task.Phase.Contains("合并", StringComparison.Ordinal))
                    return task.Phase;
                return task.ProgressPercent > 0 ? $"正在下载 {task.ProgressPercent:0}%" : "正在下载…";
            default:
                return task.Status.ToDisplayText();
        }
    }
}
