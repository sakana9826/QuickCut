using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;
using Serilog;

namespace QuickCut.Infrastructure.OnlineMedia.Services;

/// <summary>
/// 在线任务队列：把已下载完成的在线视频整理成与本地视频完全一致的 <see cref="VideoItem"/>，
/// 交给现有粗剪引擎使用；不复制任何粗剪业务逻辑。
/// </summary>
public sealed class MediaQueueService : IMediaQueueService
{
    private readonly IOnlineTaskStore _store;
    private readonly IQuickCutRepository _repo;
    private readonly IMediaAnalyzer _analyzer;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    public MediaQueueService(IOnlineTaskStore store, IQuickCutRepository repo, IMediaAnalyzer analyzer, ILogger logger)
    {
        _store = store;
        _repo = repo;
        _analyzer = analyzer;
        _logger = logger;
    }

    public Task<IReadOnlyList<DownloadTask>> GetQueueAsync(CancellationToken ct = default)
        => _store.GetTasksAsync(includeRemoved: false, ct);

    public async Task<IReadOnlyList<VideoItem>> BuildOnlineCutVideosAsync(CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tasks = await _store.GetTasksAsync(includeRemoved: false, ct).ConfigureAwait(false);
            var result = new List<VideoItem>();

            foreach (var task in tasks)
            {
                if (task.Status != DownloadStatus.Completed) continue;
                if (string.IsNullOrWhiteSpace(task.FilePath) || !File.Exists(task.FilePath)) continue;

                var video = await EnsureVideoAsync(task, ct).ConfigureAwait(false);
                if (video is null) continue;

                video.Source = VideoSource.Online;
                video.OnlineTaskId = task.Id;
                video.Platform = task.Platform.ToKey();
                if (string.IsNullOrWhiteSpace(video.FilePath)) video.FilePath = task.FilePath;
                video.SortIndex = result.Count;
                try { await _repo.UpdateVideoAsync(video, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Warning(ex, "更新在线视频排序失败：{Video}", video.Id); }
                result.Add(video);
            }

            return result;
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private async Task<VideoItem?> EnsureVideoAsync(DownloadTask task, CancellationToken ct)
    {
        try
        {
            var path = Path.GetFullPath(task.FilePath!);
            var video = await _repo.GetVideoByPathAsync(path, ct).ConfigureAwait(false);
            if (video is null && !string.IsNullOrWhiteSpace(task.SourceVideoId))
                video = await _repo.GetVideoAsync(task.SourceVideoId, ct).ConfigureAwait(false);

            var fi = new FileInfo(path);
            if (video is null)
            {
                MediaInfo? info = null;
                try { info = await _analyzer.ProbeAsync(path, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Warning(ex, "探测在线视频失败：{File}", path); }

                video = new VideoItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Source = VideoSource.Online,
                    OnlineTaskId = task.Id,
                    Platform = task.Platform.ToKey(),
                    FilePath = path,
                    FileName = fi.Name,
                    BaseName = Path.GetFileNameWithoutExtension(fi.Name),
                    Extension = fi.Extension,
                    FileSizeBytes = fi.Length,
                    Status = VideoStatus.Pending,
                    UpdatedAt = DateTimeOffset.Now
                };
                if (info is not null)
                {
                    video.DurationMs = info.DurationMs;
                    video.VideoCodec = info.VideoCodec;
                    video.AudioCodec = info.AudioCodec;
                    video.Width = info.Width;
                    video.Height = info.Height;
                    video.AvgFps = info.AvgFps;
                    video.NominalFps = info.NominalFps;
                    video.IsVfr = info.IsVfr;
                }
                await _repo.AddVideoAsync(video, ct).ConfigureAwait(false);
            }
            else if (video.Source != VideoSource.Online || video.OnlineTaskId != task.Id || video.Platform != task.Platform.ToKey())
            {
                video.Source = VideoSource.Online;
                video.OnlineTaskId = task.Id;
                video.Platform = task.Platform.ToKey();
                await _repo.UpdateVideoAsync(video, ct).ConfigureAwait(false);
            }

            if (task.SourceVideoId != video.Id)
            {
                task.SourceVideoId = video.Id;
                task.UpdatedAt = DateTimeOffset.Now;
                try { await _store.UpdateAsync(task, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Debug(ex, "回写任务素材关联失败：{Task}", task.Id); }
            }
            return video;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "构建在线粗剪队列时处理任务失败：{Task}", task.Id);
            return null;
        }
    }
}
