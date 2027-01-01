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
    /// <summary>读取某个本地文件夹任务下的全部视频（按排序号）。</summary>
    Task<IReadOnlyList<VideoItem>> GetVideosByTaskAsync(string taskId, CancellationToken ct = default);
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

    // ---- 统一任务列表（本地文件夹任务；在线任务由 download_tasks 表承载）----
    Task<IReadOnlyList<ProjectTask>> GetTasksAsync(CancellationToken ct = default);
    Task<ProjectTask?> GetTaskAsync(string id, CancellationToken ct = default);
    Task UpsertTaskAsync(ProjectTask task, CancellationToken ct = default);
    /// <summary>删除任务及其任务内视频/片段记录（不删除磁盘上的源文件与已导出文件）。</summary>
    Task DeleteTaskAsync(string id, CancellationToken ct = default);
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

/// <summary>音频波形图生成（FFmpeg showwavespic，只解码音频流，不读取整个文件到内存）。</summary>
public interface IWaveformService
{
    /// <summary>生成并缓存波形 PNG，返回文件路径；失败返回 null（界面退化为无波形的音频播放器）。</summary>
    Task<string?> GenerateWaveformAsync(string mediaPath, CancellationToken ct = default);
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

/// <summary>
/// 完整保留导出：把原视频原样复制到「_处理后」文件夹（只读源文件，不移动、不重命名、不删除），
/// 复制完成后校验文件大小与可解析性，再原子改名到正式文件；成功后任务记录才标记 full_saved。
/// </summary>
public interface IFullVideoExportService
{
    Task<FullVideoExportResult> ExportFullAsync(
        VideoItem video,
        string outputDirectory,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default);
}

public sealed class FullVideoExportResult
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public string FinalFileName { get; init; } = "";
    public string OutputPath { get; init; } = "";
    public string? Error { get; init; }
    public bool FileNameAdjusted { get; init; }
    public long OutputBytes { get; init; }
}

/// <summary>
/// 音频精确重编码导出扩展接口：音频片段默认优先「音频流复制」（-c:a copy，速度最快、无损）。
/// 流复制按音频编码帧边界截取，精度受编码帧限制；若需要编码帧精确的截取，可注册本接口的实现，
/// 流复制失败时导出服务会改用它重编码生成临时文件（默认未注册，行为保持纯流复制）。
/// </summary>
public interface IPreciseAudioExportService
{
    Task<bool> TryExportAsync(string sourcePath, long startMs, long endMs, string tempOutputPath, CancellationToken ct = default);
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
