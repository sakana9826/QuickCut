using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Core.OnlineMedia.Services;

/// <summary>下载服务：解析入队、单任务下载、顺序批量下载、取消、重试、移除与启动恢复。</summary>
public interface IMediaDownloadService
{
    /// <summary>任一任务状态变化时触发（可能来自后台线程）。</summary>
    event Action<DownloadTask>? TaskChanged;

    bool IsDownloading { get; }
    string? CurrentTaskId { get; }

    /// <summary>解析链接并加入待处理队列（视频模式）。链接无效/不支持/解析失败抛出 <see cref="OnlineMediaException"/>。</summary>
    Task<AddUrlResult> AddUrlAsync(string rawInput, CancellationToken ct = default);

    /// <summary>按指定媒体模式解析链接并入队：视频模式或仅音频模式（original / mp3 / m4a / wav）。</summary>
    Task<AddUrlResult> AddUrlAsync(string rawInput, MediaMode mode, string audioFormat, CancellationToken ct = default);

    /// <summary>按任务 ID 读取任务记录（含已移出队列的缓存记录）。</summary>
    Task<DownloadTask?> GetTaskAsync(string taskId, CancellationToken ct = default);

    /// <summary>下载单个任务（已完成的直接返回；更新任务状态并触发事件，不向外抛出媒体错误）。</summary>
    Task<DownloadTask?> DownloadTaskAsync(string taskId, CancellationToken ct = default);

    /// <summary>修改任务所选清晰度（下载中/已完成的任务不可修改）。</summary>
    Task<DownloadTask?> SetFormatAsync(string taskId, MediaFormat format, CancellationToken ct = default);

    /// <summary>修改仅音频任务的输出格式（original / mp3 / m4a / wav；下载中/已完成的任务不可修改）。</summary>
    Task<DownloadTask?> SetAudioFormatAsync(string taskId, string audioFormat, CancellationToken ct = default);

    /// <summary>记录任务封面缓存路径（供界面展示）。</summary>
    Task SetThumbnailPathAsync(string taskId, string? thumbnailPath, CancellationToken ct = default);

    /// <summary>顺序下载队列中所有未完成任务（或缓存文件丢失的任务），返回本次成功完成的数量。</summary>
    Task<int> DownloadPendingAsync(CancellationToken ct = default);

    /// <summary>重试（支持断点续传）。</summary>
    Task<DownloadTask?> RetryAsync(string taskId, CancellationToken ct = default);

    /// <summary>把任务移出队列：未完成的直接删除任务与临时文件；已完成的保留缓存文件与缓存记录。</summary>
    Task RemoveAsync(string taskId, CancellationToken ct = default);

    /// <summary>取消当前正在执行的下载（保留 .part 临时文件以便续传）。</summary>
    void CancelCurrentDownload();

    /// <summary>启动时调用：恢复被中断的下载任务、校验已完成任务的文件是否仍存在，返回受影响的任务数。</summary>
    Task<int> RecoverAsync(CancellationToken ct = default);
}

/// <summary>下载缓存管理：缓存目录、缩略图、占用统计、清理未使用缓存与容量限制。</summary>
public interface IMediaCacheService
{
    string DownloadsDirectory { get; }
    string ThumbnailsDirectory { get; }
    string TempDirectory { get; }

    /// <summary>某个任务的下载目录（Cache/Downloads/&lt;taskId&gt;）。</summary>
    string GetTaskDirectory(string taskId);

    string GetThumbnailPath(string taskId, string? extension = null);

    Task<CacheUsage> GetUsageAsync(CancellationToken ct = default);

    /// <summary>清理未使用缓存（已移出队列且不再被引用的缓存、失效缩略图、临时目录）。仍被队列/项目引用的文件绝不删除。</summary>
    Task<CacheCleanupResult> CleanupUnusedAsync(CancellationToken ct = default);

    /// <summary>清理被中断任务遗留的临时文件目录（不删队列中任务的文件）。</summary>
    Task CleanupTaskFilesAsync(string taskId, CancellationToken ct = default);

    /// <summary>超出最大容量（字节，&lt;=0 表示不限）时，按最旧优先清理未使用缓存；绝不删仍被引用的文件。</summary>
    Task<CacheCleanupResult> EnforceLimitAsync(long maxBytes, CancellationToken ct = default);
}

/// <summary>在线任务队列服务：队列读取与统一粗剪队列构建。</summary>
public interface IMediaQueueService
{
    /// <summary>仍在队列中的任务（按加入顺序）。</summary>
    Task<IReadOnlyList<DownloadTask>> GetQueueAsync(CancellationToken ct = default);

    /// <summary>
    /// 把队列中已下载完成的视频整理为统一的本地媒体任务（videos，source = online），返回按队列顺序排列的粗剪队列。
    /// 这些 VideoItem 直接交给现有粗剪引擎，后续播放、打点、标签、命名、导出完全一致。
    /// </summary>
    Task<IReadOnlyList<VideoItem>> BuildOnlineCutVideosAsync(CancellationToken ct = default);
}
