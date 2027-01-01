namespace QuickCut.Core.Models;

/// <summary>视频来源：本地文件夹扫描（离线可用）或在线解析下载。两者共用同一套粗剪 / 导出引擎。</summary>
public enum VideoSource
{
    Local = 0,
    Online = 1
}

public enum VideoStatus
{
    Pending = 0,
    InProgress = 1,
    Completed = 2,
    CompletedWithErrors = 3
}

/// <summary>原视频在「_处理后」文件夹中的处理结果：trimmed = 已导出保留片段；full_saved = 原视频完整保留。</summary>
public enum VideoResultKind
{
    None = 0,
    Trimmed = 1,
    FullSaved = 2
}

public enum ClipExportStatus
{
    NotExported = 0,
    Exporting = 1,
    Exported = 2,
    Failed = 3,
    Cancelled = 4
}

public static class ClipExportStatusExtensions
{
    public static string ToDisplayText(this ClipExportStatus status) => status switch
    {
        ClipExportStatus.NotExported => "待导出",
        ClipExportStatus.Exporting => "正在导出",
        ClipExportStatus.Exported => "已导出",
        ClipExportStatus.Failed => "导出失败",
        ClipExportStatus.Cancelled => "已取消",
        _ => "未知"
    };

    public static string ToDisplayText(this VideoStatus status) => status switch
    {
        VideoStatus.Pending => "待处理",
        VideoStatus.InProgress => "粗剪中",
        VideoStatus.Completed => "已处理",
        VideoStatus.CompletedWithErrors => "有失败片段",
        _ => "未知"
    };

    public static string ToKey(this VideoResultKind kind) => kind switch
    {
        VideoResultKind.Trimmed => "trimmed",
        VideoResultKind.FullSaved => "full_saved",
        _ => "none"
    };

    public static VideoResultKind ParseResultKey(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "trimmed" => VideoResultKind.Trimmed,
        "full_saved" => VideoResultKind.FullSaved,
        _ => VideoResultKind.None
    };

    public static string ToDisplayText(this VideoResultKind kind) => kind switch
    {
        VideoResultKind.Trimmed => "已处理（放弃原片段）",
        VideoResultKind.FullSaved => "已处理（保留原片段）",
        _ => ""
    };
}
