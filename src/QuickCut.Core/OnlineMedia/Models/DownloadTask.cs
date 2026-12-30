using QuickCut.Core.Models;

namespace QuickCut.Core.OnlineMedia.Models;

/// <summary>一条在线视频下载任务（同时充当下载队列项与下载缓存记录，持久化到 SQLite）。</summary>
public sealed class DownloadTask
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public OnlinePlatform Platform { get; set; }
    public string RemoteId { get; set; } = "";
    public string Extractor { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uploader { get; set; } = "";
    public long DurationMs { get; set; }
    public string? ThumbnailUrl { get; set; }
    public string? ThumbnailPath { get; set; }

    /// <summary>所选清晰度（选择器与展示标签）。</summary>
    public string FormatSelector { get; set; } = "best";
    public string FormatLabel { get; set; } = "";
    public string? Extension { get; set; }
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public long? EstimatedSizeBytes { get; set; }

    public DownloadStatus Status { get; set; } = DownloadStatus.Ready;
    public double ProgressPercent { get; set; }
    public long? DownloadedBytes { get; set; }
    public long? TotalBytes { get; set; }
    public double? SpeedBps { get; set; }
    public double? EtaSeconds { get; set; }

    /// <summary>当前阶段说明：「等待下载」「正在下载」「正在合并音视频…」「下载完成」等。</summary>
    public string Phase { get; set; } = "等待下载";

    /// <summary>下载并校验后的最终本地文件路径（位于缓存 Downloads 目录）。</summary>
    public string? FilePath { get; set; }
    public long FileSizeBytes { get; set; }

    /// <summary>面向用户的失败原因。</summary>
    public string? ErrorMessage { get; set; }
    /// <summary>yt-dlp 原始错误摘要，仅用于日志与排查，不在主界面直接暴露。</summary>
    public string? ErrorDetail { get; set; }

    /// <summary>下载完成后创建/关联的统一本地媒体任务（videos.id，source = online）。</summary>
    public string? SourceVideoId { get; set; }

    public int SortOrder { get; set; }
    /// <summary>是否仍在队列中（false = 已移出队列，仅作为缓存记录保留，可被清理）。</summary>
    public bool InQueue { get; set; } = true;

    /// <summary>可用清晰度列表（JSON 持久化）。</summary>
    public List<MediaFormat> Formats { get; set; } = new();

    /// <summary>媒体模式：视频（含音频）或仅音频。</summary>
    public MediaMode MediaMode { get; set; } = MediaMode.Video;
    /// <summary>仅音频模式的输出格式：original（原始最佳音频，默认）/ mp3 / m4a / wav。</summary>
    public string AudioFormat { get; set; } = AudioFormats.Original;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public string PlatformLabel => Platform.ToDisplayName();
    public bool IsCompleted => Status == DownloadStatus.Completed;
    public bool IsDownloading => Status == DownloadStatus.Downloading;
    public bool IsAudioMode => MediaMode == MediaMode.Audio;

    public DownloadTask Clone()
    {
        return new DownloadTask
        {
            Id = Id, Url = Url, Platform = Platform, RemoteId = RemoteId, Extractor = Extractor, Title = Title,
            Uploader = Uploader, DurationMs = DurationMs, ThumbnailUrl = ThumbnailUrl, ThumbnailPath = ThumbnailPath,
            FormatSelector = FormatSelector, FormatLabel = FormatLabel, Extension = Extension,
            VideoWidth = VideoWidth, VideoHeight = VideoHeight, EstimatedSizeBytes = EstimatedSizeBytes,
            Status = Status, ProgressPercent = ProgressPercent, DownloadedBytes = DownloadedBytes, TotalBytes = TotalBytes,
            SpeedBps = SpeedBps, EtaSeconds = EtaSeconds, Phase = Phase, FilePath = FilePath, FileSizeBytes = FileSizeBytes,
            ErrorMessage = ErrorMessage, ErrorDetail = ErrorDetail, SourceVideoId = SourceVideoId, SortOrder = SortOrder,
            InQueue = InQueue, Formats = Formats.Select(f => new MediaFormat
            {
                Id = f.Id, FormatId = f.FormatId, Label = f.Label, Width = f.Width, Height = f.Height, Fps = f.Fps,
                Extension = f.Extension, VideoCodec = f.VideoCodec, AudioCodec = f.AudioCodec,
                EstimatedSizeBytes = f.EstimatedSizeBytes, IsBest = f.IsBest
            }).ToList(),
            MediaMode = MediaMode, AudioFormat = AudioFormat,
            CreatedAt = CreatedAt, UpdatedAt = UpdatedAt, StartedAt = StartedAt, CompletedAt = CompletedAt
        };
    }
}

/// <summary>添加到队列的结果（新建 / 已在队列 / 命中缓存）。</summary>
public sealed class AddUrlResult
{
    public DownloadTask Task { get; init; } = new();
    public bool IsNew { get; init; }
    public bool CacheHit { get; init; }
    public bool AlreadyInQueue { get; init; }
    public string Message { get; init; } = "";
}

public sealed class DownloadRequest
{
    public string TaskId { get; init; } = "";
    public string Url { get; init; } = "";
    public string FormatSelector { get; init; } = "best";
    public string OutputDirectory { get; init; } = "";
    /// <summary>媒体模式：视频（默认）或仅音频。</summary>
    public MediaMode MediaMode { get; init; } = MediaMode.Video;
    /// <summary>仅音频模式的输出格式（original / mp3 / m4a / wav）。</summary>
    public string AudioFormat { get; init; } = AudioFormats.Original;
}

public sealed class DownloadProgress
{
    public string TaskId { get; init; } = "";
    public string Phase { get; init; } = "正在下载";
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public double? SpeedBps { get; init; }
    public double? EtaSeconds { get; init; }
    public double Percent { get; init; }
}

public sealed class DownloadResult
{
    public string FilePath { get; init; } = "";
    public long SizeBytes { get; init; }
}

/// <summary>底层解析器当前下载状态快照（GetDownloadStatus 返回值）。</summary>
public sealed class DownloadStatusSnapshot
{
    public string? TaskId { get; init; }
    public bool IsDownloading { get; init; }
    public string Phase { get; init; } = "空闲";
    public long? DownloadedBytes { get; init; }
    public long? TotalBytes { get; init; }
    public double? SpeedBps { get; init; }
    public double? EtaSeconds { get; init; }
    public double Percent { get; init; }
}

public sealed class CacheUsage
{
    public long DownloadsBytes { get; init; }
    public long ThumbnailsBytes { get; init; }
    public long TempBytes { get; init; }
    public long UnusedBytes { get; init; }
    public int FileCount { get; init; }
    public int TaskCount { get; init; }
    public int UnusedFileCount { get; init; }
    public long TotalBytes => DownloadsBytes + ThumbnailsBytes + TempBytes;
}

public sealed class CacheCleanupResult
{
    public long FreedBytes { get; init; }
    public int DeletedFiles { get; init; }
    public int DeletedTasks { get; init; }
    public long RemainingBytes { get; init; }
}
