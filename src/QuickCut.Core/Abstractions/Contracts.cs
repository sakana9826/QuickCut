using QuickCut.Core.Models;

namespace QuickCut.Core.Abstractions;

public interface IQuickCutRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<ProjectState> GetProjectAsync(CancellationToken ct = default);
    Task SaveProjectAsync(ProjectState project, CancellationToken ct = default);
    Task ResetProjectDataAsync(string inputDirectory, string outputDirectory, CancellationToken ct = default);
    Task UpdateProjectFoldersAsync(string inputDirectory, string outputDirectory, CancellationToken ct = default);
    Task SetCurrentVideoAsync(string? videoId, CancellationToken ct = default);

    /// <summary>按来源获取视频列表（默认只返回本地文件夹来源；在线视频不会被本地项目同步影响）。</summary>
    Task<IReadOnlyList<VideoItem>> GetVideosAsync(VideoSource source = VideoSource.Local, CancellationToken ct = default);
    Task<VideoItem?> GetVideoAsync(string id, CancellationToken ct = default);
    /// <summary>按文件路径查找视频记录（在线缓存命中时复用已有任务与片段）。</summary>
    Task<VideoItem?> GetVideoByPathAsync(string filePath, CancellationToken ct = default);
    Task AddVideoAsync(VideoItem video, CancellationToken ct = default);
    Task UpdateVideoAsync(VideoItem video, CancellationToken ct = default);
    Task DeleteVideosAsync(IEnumerable<string> ids, CancellationToken ct = default);

    Task<IReadOnlyList<ClipItem>> GetClipsAsync(string videoId, CancellationToken ct = default);
    Task<ClipItem?> GetClipAsync(string clipId, CancellationToken ct = default);
    Task<IReadOnlyList<ClipItem>> GetAllClipsAsync(CancellationToken ct = default);
    Task AddClipAsync(ClipItem clip, IEnumerable<string> tagIds, CancellationToken ct = default);
    Task UpdateClipAsync(ClipItem clip, IEnumerable<string>? tagIds = null, CancellationToken ct = default);
    Task DeleteClipAsync(string clipId, CancellationToken ct = default);

    /// <summary>把上次异常退出时滞留在“正在导出”的片段标记为失败，绝不自动判成功。</summary>
    Task<IReadOnlyList<ClipItem>> RecoverInterruptedExportsAsync(DateTimeOffset now, string errorMessage, CancellationToken ct = default);

    Task<IReadOnlyList<TagDefinition>> GetTagsAsync(CancellationToken ct = default);
    Task AddTagAsync(TagDefinition tag, CancellationToken ct = default);
    Task UpdateTagAsync(TagDefinition tag, CancellationToken ct = default);
    Task DeleteTagAsync(string tagId, CancellationToken ct = default);
    Task SaveTagOrderAsync(IEnumerable<TagDefinition> tags, CancellationToken ct = default);

    Task<IReadOnlyList<TagPreset>> GetPresetsAsync(CancellationToken ct = default);
    Task SavePresetAsync(TagPreset preset, CancellationToken ct = default);
    Task DeletePresetAsync(string presetId, CancellationToken ct = default);

    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);
}

public interface IMediaAnalyzer
{
    Task<MediaInfo> ProbeAsync(string filePath, CancellationToken ct = default);
    Task<MediaAnalysis> AnalyzeAsync(string filePath, CancellationToken ct = default);
}

public interface IFfmpegTools
{
    string FfmpegPath { get; }
    string FfprobePath { get; }
    void Configure(string? ffmpegOverride, string? ffprobeOverride);
    Task<ToolVersionResult> DetectAsync(string? ffmpegOverride, string? ffprobeOverride, CancellationToken ct = default);
}

public sealed class ToolVersionResult
{
    public bool Success { get; init; }
    public string FfmpegPath { get; init; } = "";
    public string FfprobePath { get; init; } = "";
    public string FfmpegVersion { get; init; } = "";
    public string FfprobeVersion { get; init; } = "";
    public string Summary => Success ? $"FFmpeg {FfmpegVersion} · FFprobe {FfprobeVersion}" : ErrorMessage;
    public string ErrorMessage { get; init; } = "";
    public bool IsBundled { get; init; }
}

public interface IThumbnailService
{
    Task<string?> GenerateThumbnailAsync(string videoPath, long timeMs, string clipId, CancellationToken ct = default);
}

public interface IClipExportService
{
    Task<ExportBatchResult> ExportBatchAsync(
        VideoItem video,
        IReadOnlyList<ClipItem> clips,
        string outputDirectory,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default);
}

public sealed class ExportProgress
{
    public string ClipId { get; init; } = "";
    public int ClipNumber { get; init; }
    public string FileName { get; init; } = "";
    public int TotalCount { get; init; }
    public int CompletedCount { get; init; }
    public double ClipFraction { get; init; }
    public double OverallFraction { get; init; }
    public string Message { get; init; } = "";
    public ClipExportStatus? Status { get; init; }
}

public sealed class ClipExportResult
{
    public string ClipId { get; init; } = "";
    public int ClipNumber { get; init; }
    public string RequestedFileName { get; init; } = "";
    public string FinalFileName { get; init; } = "";
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public string? Error { get; init; }
    public bool FileNameAdjusted { get; init; }
    public long OutputBytes { get; init; }
}

public sealed class ExportBatchResult
{
    public IReadOnlyList<ClipExportResult> Items { get; init; } = Array.Empty<ClipExportResult>();
    public int SuccessCount { get; init; }
    public int FailedCount { get; init; }
    public int CancelledCount { get; init; }
    public int AlreadyExportedCount { get; init; }
    public bool WasCancelled { get; init; }
    public string? BatchError { get; init; }

    public bool AllSucceeded => BatchError is null && FailedCount == 0 && CancelledCount == 0 && !WasCancelled;
}
