namespace QuickCut.Core.Models;

/// <summary>任务类型：本地文件夹批量任务 / 在线媒体任务。</summary>
public enum ProjectTaskType
{
    LocalFolder = 0,
    OnlineMedia = 1
}

/// <summary>媒体模式：视频（含音频）或仅音频。</summary>
public enum MediaMode
{
    Video = 0,
    Audio = 1
}

/// <summary>首页任务卡片使用的统一状态集合。</summary>
public enum ProjectTaskStatus
{
    Waiting = 0,
    Downloading = 1,
    DownloadCompleted = 2,
    Cutting = 3,
    WaitingExport = 4,
    Exporting = 5,
    Paused = 6,
    DownloadFailed = 7,
    ExportFailed = 8,
    Completed = 9,
    Abandoned = 10
}

public static class ProjectTaskStatuses
{
    public static string ToDisplayText(this ProjectTaskStatus s) => s switch
    {
        ProjectTaskStatus.Waiting => "等待处理",
        ProjectTaskStatus.Downloading => "正在下载",
        ProjectTaskStatus.DownloadCompleted => "下载完成",
        ProjectTaskStatus.Cutting => "正在粗剪",
        ProjectTaskStatus.WaitingExport => "待确认处理",
        ProjectTaskStatus.Exporting => "正在导出",
        ProjectTaskStatus.Paused => "已暂停",
        ProjectTaskStatus.DownloadFailed => "下载失败",
        ProjectTaskStatus.ExportFailed => "导出失败",
        ProjectTaskStatus.Completed => "已完成",
        ProjectTaskStatus.Abandoned => "已放弃",
        _ => "等待处理"
    };

    public static string ToKey(this ProjectTaskStatus s) => s switch
    {
        ProjectTaskStatus.Waiting => "waiting",
        ProjectTaskStatus.Downloading => "downloading",
        ProjectTaskStatus.DownloadCompleted => "downloaded",
        ProjectTaskStatus.Cutting => "cutting",
        ProjectTaskStatus.WaitingExport => "waiting_export",
        ProjectTaskStatus.Exporting => "exporting",
        ProjectTaskStatus.Paused => "paused",
        ProjectTaskStatus.DownloadFailed => "download_failed",
        ProjectTaskStatus.ExportFailed => "export_failed",
        ProjectTaskStatus.Completed => "completed",
        ProjectTaskStatus.Abandoned => "abandoned",
        _ => "waiting"
    };

    public static ProjectTaskStatus ParseKey(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "downloading" => ProjectTaskStatus.Downloading,
        "downloaded" => ProjectTaskStatus.DownloadCompleted,
        "cutting" => ProjectTaskStatus.Cutting,
        "waiting_export" => ProjectTaskStatus.WaitingExport,
        "exporting" => ProjectTaskStatus.Exporting,
        "paused" => ProjectTaskStatus.Paused,
        "download_failed" => ProjectTaskStatus.DownloadFailed,
        "export_failed" => ProjectTaskStatus.ExportFailed,
        "completed" => ProjectTaskStatus.Completed,
        "abandoned" => ProjectTaskStatus.Abandoned,
        _ => ProjectTaskStatus.Waiting
    };

    /// <summary>首页统计分组：是否属于「处理中」（正在运行、会随时间自动推进）。</summary>
    public static bool IsActive(this ProjectTaskStatus s) => s is ProjectTaskStatus.Downloading or ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting;

    /// <summary>首页统计分组：是否属于「待继续」（未完成、当前也没有在运行）。</summary>
    public static bool IsPendingContinue(this ProjectTaskStatus s) =>
        s is ProjectTaskStatus.Waiting or ProjectTaskStatus.DownloadCompleted or ProjectTaskStatus.WaitingExport
            or ProjectTaskStatus.Paused or ProjectTaskStatus.DownloadFailed or ProjectTaskStatus.ExportFailed;
}

/// <summary>本地文件夹任务（持久化在 tasks 表）。在线任务继续由 download_tasks 表承载，首页统一投影为任务卡片。</summary>
public sealed class ProjectTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public ProjectTaskType TaskType { get; set; } = ProjectTaskType.LocalFolder;
    public MediaMode MediaType { get; set; } = MediaMode.Video;
    /// <summary>本地任务为输入文件夹路径；在线任务为原始链接。</summary>
    public string Source { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public bool Recursive { get; set; }
    public ProjectTaskStatus Status { get; set; } = ProjectTaskStatus.Waiting;
    public double Progress { get; set; }
    public string? CurrentItemId { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset LastAccessedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>首页统一任务列表中的一张卡片（本地文件夹任务与在线任务统一投影）。</summary>
public sealed class TaskBoardItem
{
    public string Id { get; set; } = "";
    public bool IsOnline { get; set; }
    /// <summary>旧版本遗留的单一本地项目（videos 中 task_id 为空）投影出来的任务。</summary>
    public bool IsLegacy { get; set; }
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public MediaMode MediaMode { get; set; } = MediaMode.Video;
    public ProjectTaskStatus Status { get; set; } = ProjectTaskStatus.Waiting;
    public double ProgressPercent { get; set; }
    public string ProgressText { get; set; } = "";
    public string CurrentItemText { get; set; } = "";
    public string ClipText { get; set; } = "";
    public int VideoTotal { get; set; }
    public int VideoDone { get; set; }
    /// <summary>已粗剪（点过保留 / 放弃）的视频数量。</summary>
    public int DecidedCount { get; set; }
    /// <summary>还有多少视频没选保留 / 放弃。</summary>
    public int UndecidedCount => Math.Max(0, VideoTotal - DecidedCount);
    /// <summary>该任务是否有可以「确认处理」的视频（至少已完成粗剪；为 false 时点了也只会提示先去粗剪）。</summary>
    public bool CanConfirmProcess { get; set; }
    /// <summary>最近一次确认处理的输出文件夹（已导出时展示）。</summary>
    public string? OutputDirectory { get; set; }
    public string OutputText => string.IsNullOrWhiteSpace(OutputDirectory) ? "" : "已导出到：" + OutputDirectory;
    public int ClipCount { get; set; }
    public int ExportedCount { get; set; }
    public int PendingClipCount { get; set; }
    public string? CoverPath { get; set; }
    /// <summary>本地任务缺少封面时，用于生成封面的视频文件路径（在线任务直接使用下载封面，不需要它）。</summary>
    public string? CoverSourcePath { get; set; }
    /// <summary>封面缓存键（本地任务 ID / legacy_local），缩略图服务按它缓存封面文件，避免重复抽帧。</summary>
    public string? CoverKey { get; set; }
    /// <summary>抽帧时间点（毫秒）。</summary>
    public long CoverTimeMs { get; set; }
    public string? Platform { get; set; }
    public string? Author { get; set; }
    public string? OnlineTaskId { get; set; }
    public string? DownloadStatusText { get; set; }
    public string? CutStatusText { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastAccessedAt { get; set; }
    public string ActionText { get; set; } = "继续处理";
    public bool CanContinue { get; set; } = true;
    public bool CanAbandon { get; set; } = true;
    public string StatusText => Status.ToDisplayText();
    public string ModeText => MediaMode == MediaMode.Audio ? "仅音频" : "视频";
}
