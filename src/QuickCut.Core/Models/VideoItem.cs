namespace QuickCut.Core.Models;

public sealed class VideoItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string BaseName { get; set; } = "";
    public string Extension { get; set; } = "";
    public int SortIndex { get; set; }
    public long DurationMs { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double AvgFps { get; set; }
    public double NominalFps { get; set; }
    public bool IsVfr { get; set; }
    public long FileSizeBytes { get; set; }
    public VideoStatus Status { get; set; } = VideoStatus.Pending;
    public long PlaybackPositionMs { get; set; }
    public long? InPointMs { get; set; }
    public long? OutPointMs { get; set; }
    public int NextClipNumber { get; set; } = 1;
    public string? ErrorMessage { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>处理结果：none = 未完成；trimmed = 粗剪片段已全部导出；full_saved = 原视频已完整导出。</summary>
    public VideoResultKind ResultKind { get; set; } = VideoResultKind.None;
    /// <summary>导出成功后的落盘路径（trimmed 时为第一个已导出片段路径，full_saved 时为完整保留文件路径）。</summary>
    public string? OutputFilePath { get; set; }
    /// <summary>所有必要导出文件全部成功生成并校验通过的时间；未完成时为 null。</summary>
    public DateTimeOffset? CompletedAt { get; set; }
    /// <summary>扫描时记录的原文件最后修改时间（UTC Ticks），用于重扫时按路径 + 文件信息匹配历史记录。</summary>
    public long SourceModifiedUtcTicks { get; set; }

    /// <summary>来源：本地文件夹（默认）或在线下载（缓存文件）。</summary>
    public VideoSource Source { get; set; } = VideoSource.Local;
    /// <summary>在线视频对应的下载任务 ID（source = Online 时有值）。</summary>
    public string? OnlineTaskId { get; set; }
    /// <summary>在线视频平台键（youtube / bilibili / xiaohongshu / douyin / tiktok）。</summary>
    public string? Platform { get; set; }
    /// <summary>所属本地文件夹任务 ID（tasks 表）；旧版本遗留的单一本地项目为 null。</summary>
    public string? TaskId { get; set; }

    public bool IsOnline => Source == VideoSource.Online;
    /// <summary>纯音频素材（在线「仅音频模式」下载的音频，或本身没有视频流）：没有视频画面，用音频播放器与波形粗剪。</summary>
    public bool IsAudioOnly => string.IsNullOrWhiteSpace(VideoCodec) || Width <= 0;
    public bool IsAnalyzed => DurationMs > 0 && (!string.IsNullOrWhiteSpace(VideoCodec) || !string.IsNullOrWhiteSpace(AudioCodec));

    /// <summary>只有状态为已完成且带有明确导出结果（trimmed / full_saved）才算真正处理完成。</summary>
    public bool IsCompleted => Status == VideoStatus.Completed && ResultKind != VideoResultKind.None;
    /// <summary>持久化在任务记录中的结果标记：trimmed / full_saved / none。</summary>
    public string ResultKey => ResultKind.ToKey();
    /// <summary>粗剪完成状态：只要点过「保留 / 放弃」并全部导出成功即为已粗剪；没点过就是未粗剪。</summary>
    public bool IsTrimFinished => Status == VideoStatus.Completed && ResultKind != VideoResultKind.None;
    public string TrimStatusText => IsTrimFinished ? "已粗剪" : "未粗剪";
    /// <summary>原片段处理结果：保留 / 放弃 / 尚未选择。</summary>
    public string OriginalHandlingText => ResultKind switch
    {
        VideoResultKind.FullSaved => "原片段：保留",
        VideoResultKind.Trimmed => "原片段：放弃",
        _ => "原片段：未选"
    };
    public string StatusDisplayText => IsTrimFinished
        ? (ResultKind == VideoResultKind.FullSaved ? "已粗剪 · 原片段保留 (full_saved)" : "已粗剪 · 原片段放弃 (trimmed)")
        : Status.ToDisplayText();
}

public sealed class ClipItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string VideoId { get; set; } = "";
    public int Number { get; set; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public long ActualStartMs { get; set; }
    public long ActualEndMs { get; set; }
    public string FileName { get; set; } = "";
    public string? ThumbnailPath { get; set; }
    public ClipExportStatus ExportStatus { get; set; } = ClipExportStatus.NotExported;
    public string? ExportError { get; set; }
    public string? TempPath { get; set; }
    public string? ExportedPath { get; set; }
    public DateTimeOffset? ExportedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public List<TagDefinition> Tags { get; set; } = new();

    public long DurationMs => Math.Max(0, EndMs - StartMs);
    public long ActualDurationMs => Math.Max(0, ActualEndMs - ActualStartMs);
    public bool IsKeyframeSnapped => ActualStartMs != StartMs || ActualEndMs != EndMs;
    public bool IsExported => ExportStatus == ClipExportStatus.Exported;
    public bool NeedsExport => ExportStatus != ClipExportStatus.Exported;
}

public sealed class ProjectState
{
    public string InputDirectory { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public string? CurrentVideoId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}
