namespace QuickCut.Core.Models;

public enum VideoStatus
{
    Pending = 0,
    InProgress = 1,
    Completed = 2,
    CompletedWithErrors = 3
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
}
