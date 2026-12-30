using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.Infrastructure.OnlineMedia.Services;

/// <summary>
/// 在线视频下载服务：解析入队 → 顺序下载 → FFprobe 校验 → 生成统一本地媒体任务（videos, source=online）。
/// 下载失败或校验失败绝不会生成有效的视频素材记录；第一阶段同一时间只允许一个下载。
/// </summary>
public sealed class MediaDownloadService : IMediaDownloadService
{
    private readonly IOnlineTaskStore _store;
    private readonly IOnlineMediaResolver _resolver;
    private readonly IMediaAnalyzer _analyzer;
    private readonly IMediaCacheService _cache;
    private readonly IQuickCutRepository _repo;
    private readonly ISettingsService _settings;
    private readonly ILogger _logger;

    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly SemaphoreSlim _addLock = new(1, 1);
    private string? _currentTaskId;
    private long _lastPersistTick;

    public event Action<DownloadTask>? TaskChanged;

    public MediaDownloadService(
        IOnlineTaskStore store,
        IOnlineMediaResolver resolver,
        IMediaAnalyzer analyzer,
        IMediaCacheService cache,
        IQuickCutRepository repo,
        ISettingsService settings,
        ILogger logger)
    {
        _store = store;
        _resolver = resolver;
        _analyzer = analyzer;
        _cache = cache;
        _repo = repo;
        _settings = settings;
        _logger = logger;
    }

    public bool IsDownloading => _currentTaskId is not null;
    public string? CurrentTaskId => _currentTaskId;

    // ---------------- 解析入队 ----------------

    public Task<AddUrlResult> AddUrlAsync(string rawInput, CancellationToken ct = default)
        => AddUrlAsync(rawInput, MediaMode.Video, AudioFormats.Original, ct);

    /// <summary>按指定媒体模式解析入队：视频模式（默认）或仅音频模式（原始最佳音频 / MP3 / M4A / WAV）。</summary>
    public async Task<AddUrlResult> AddUrlAsync(string rawInput, MediaMode mode, string audioFormat, CancellationToken ct = default)
    {
        audioFormat = AudioFormats.Normalize(audioFormat);
        if (!OnlineUrlParser.TryExtractUrl(rawInput, out var url, out var urlError))
            throw new OnlineMediaException(OnlineErrorKind.InvalidUrl, urlError);

        var platform = _resolver.DetectPlatform(url);
        if (platform == OnlinePlatform.Unknown)
        {
            throw new OnlineMediaException(
                OnlineErrorKind.UnsupportedPlatform,
                $"暂不支持该平台。目前支持 {OnlinePlatforms.SupportedListText} 的视频链接。");
        }

        await _addLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            OnlineMediaInfo info;
            try
            {
                info = await _resolver.GetVideoInfoAsync(url, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (OnlineMediaException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "解析链接失败：{Url}", url);
                throw new OnlineMediaException(OnlineErrorKind.Unknown, OnlineErrorMapper.ParseFallback, ex.ToString(), ex);
            }

            var remotePlatform = info.Platform == OnlinePlatform.Unknown ? platform : info.Platform;
            info.Platform = remotePlatform;
            var now = DateTimeOffset.Now;

            // 1) 队列中已有同一视频（且媒体模式一致）：不重复解析下载
            //    同一链接的视频版与音频版互不冲突：模式不同时各自独立成任务（视频模式与仅音频模式可同时存在）
            var inQueue = await _store.FindByRemoteAsync(remotePlatform, info.RemoteId, ct).ConfigureAwait(false);
            if (inQueue is not null && inQueue.MediaMode == mode)
            {
                Fire(inQueue);
                var cachedCompleted = inQueue.Status == DownloadStatus.Completed && FileExists(inQueue.FilePath);
                return new AddUrlResult
                {
                    Task = inQueue,
                    IsNew = false,
                    AlreadyInQueue = true,
                    CacheHit = cachedCompleted,
                    Message = cachedCompleted ? "该视频已在队列中（缓存可用），无需重复下载。" : "该视频已在待处理队列中。"
                };
            }

            // 2) 命中已完成缓存：不重复下载完整文件（仅当媒体模式与音频格式一致时才算命中）
            var cached = await _store.FindCompletedByRemoteAsync(remotePlatform, info.RemoteId, ct).ConfigureAwait(false);
            bool cacheCompatible = cached is not null && cached.MediaMode == mode &&
                (mode == MediaMode.Video || AudioFormats.Normalize(cached.AudioFormat) == audioFormat);
            if (cached is not null && !cacheCompatible)
            {
                // 已有缓存是另一种媒体模式：不复用，另建一条任务记录（同一远程视频允许同时存在视频版与音频版）
                var existingOther = cached;
                cached = null;
                _logger.Information("缓存记录媒体模式不匹配（已有 {Mode}/{Fmt}），为 {NewMode}/{NewFmt} 新建任务",
                    existingOther.MediaMode, existingOther.AudioFormat, mode, audioFormat);
            }
            if (cached is not null && FileExists(cached.FilePath))
            {
                if (!cached.InQueue)
                {
                    cached.InQueue = true;
                    cached.SortOrder = await _store.GetNextSortOrderAsync(ct).ConfigureAwait(false);
                }
                cached.UpdatedAt = now;
                if (string.IsNullOrWhiteSpace(cached.Phase) || cached.Phase is "下载失败" or "已取消" or "下载中断")
                    cached.Phase = "已从缓存恢复";
                await _store.UpdateAsync(cached, ct).ConfigureAwait(false);
                await EnsureVideoRecordAsync(cached, null, CancellationToken.None).ConfigureAwait(false);
                await _store.UpdateAsync(cached, ct).ConfigureAwait(false);
                Fire(cached);
                _logger.Information("命中下载缓存：{Platform} {Id} → {File}", cached.Platform, cached.RemoteId, cached.FilePath);
                return new AddUrlResult
                {
                    Task = cached,
                    IsNew = false,
                    CacheHit = true,
                    AlreadyInQueue = false,
                    Message = "已命中下载缓存，无需重复下载，已加入队列。"
                };
            }

            // 3) 缓存记录存在但文件已丢失：复用记录重新下载
            DownloadTask task;
            if (cached is not null)
            {
                task = cached;
                ResetForNewAttempt(task, info, now);
                task.InQueue = true;
                task.SortOrder = await _store.GetNextSortOrderAsync(ct).ConfigureAwait(false);
                await _store.UpdateAsync(task, ct).ConfigureAwait(false);
                _logger.Information("缓存文件已丢失，重新加入队列：{Platform} {Id}", task.Platform, task.RemoteId);
            }
            else
            {
                task = new DownloadTask
                {
                    Id = Guid.NewGuid().ToString("N"),
                    InQueue = true,
                    SortOrder = await _store.GetNextSortOrderAsync(ct).ConfigureAwait(false),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                ResetForNewAttempt(task, info, now);
                ApplyMode(task, mode, audioFormat);
                await _store.AddAsync(task, ct).ConfigureAwait(false);
                _logger.Information("解析入队：{Platform} {Id} 《{Title}》 清晰度 {Formats} 档", task.Platform, task.RemoteId, task.Title, task.Formats.Count);
            }

            Fire(task);
            return new AddUrlResult
            {
                Task = task,
                IsNew = true,
                Message = cached is not null
                    ? "原缓存文件已不存在，已重新加入下载队列。"
                    : "解析成功，已加入下载队列。"
            };
        }
        finally
        {
            _addLock.Release();
        }
    }

    /// <summary>设置任务的媒体模式与音频格式对应的格式选择器 / 展示标签。</summary>
    private static void ApplyMode(DownloadTask task, MediaMode mode, string audioFormat)
    {
        task.MediaMode = mode;
        if (mode != MediaMode.Audio)
        {
            task.AudioFormat = AudioFormats.Original;
            var chosen = task.Formats.FirstOrDefault(f => f.IsBest) ?? task.Formats.FirstOrDefault();
            task.FormatSelector = string.IsNullOrWhiteSpace(chosen?.Id) ? "best" : chosen!.Id;
            task.FormatLabel = chosen?.Label ?? "最佳画质（自动）";
            task.Extension = chosen?.Extension ?? "mp4";
            task.VideoWidth = chosen?.Width ?? 0;
            task.VideoHeight = chosen?.Height ?? 0;
            task.EstimatedSizeBytes = chosen?.EstimatedSizeBytes;
            return;
        }

        var fmt = AudioFormats.Normalize(audioFormat);
        task.AudioFormat = fmt;
        task.FormatSelector = "bestaudio/best";
        task.FormatLabel = fmt switch
        {
            AudioFormats.Mp3 => "仅音频 · MP3（FFmpeg 转换）",
            AudioFormats.M4a => "仅音频 · M4A（FFmpeg 转换）",
            AudioFormats.Wav => "仅音频 · WAV（FFmpeg 转换）",
            _ => "仅音频 · 原始最佳音频（保留原编码）"
        };
        task.Extension = fmt == AudioFormats.Original ? "m4a" : fmt;
        task.VideoWidth = 0;
        task.VideoHeight = 0;
        task.EstimatedSizeBytes = null;
    }

    private static void ResetForNewAttempt(DownloadTask task, OnlineMediaInfo info, DateTimeOffset now)
    {
        task.Url = info.WebPageUrl;
        task.Platform = info.Platform;
        task.RemoteId = info.RemoteId;
        task.Extractor = info.Extractor;
        task.Title = string.IsNullOrWhiteSpace(info.Title) ? "在线视频" : info.Title;
        task.Uploader = info.Uploader ?? "";
        task.DurationMs = info.DurationMs;
        task.ThumbnailUrl = info.ThumbnailUrl;
        task.Formats = info.Formats.Select(CloneFormat).ToList();

        var chosen = info.Formats.FirstOrDefault(f => f.IsBest) ?? info.Formats.FirstOrDefault();
        task.FormatSelector = string.IsNullOrWhiteSpace(chosen?.Id) ? "best" : chosen!.Id;
        task.FormatLabel = chosen?.Label ?? "最佳画质（自动）";
        task.Extension = chosen?.Extension ?? "mp4";
        task.VideoWidth = chosen?.Width ?? 0;
        task.VideoHeight = chosen?.Height ?? 0;
        task.EstimatedSizeBytes = chosen?.EstimatedSizeBytes;
        if (task.MediaMode == MediaMode.Audio) ApplyMode(task, MediaMode.Audio, task.AudioFormat);

        task.Status = DownloadStatus.Ready;
        task.ProgressPercent = 0;
        task.DownloadedBytes = null;
        task.TotalBytes = null;
        task.SpeedBps = null;
        task.EtaSeconds = null;
        task.Phase = "等待下载";
        task.FilePath = null;
        task.FileSizeBytes = 0;
        task.ErrorMessage = null;
        task.ErrorDetail = null;
        task.SourceVideoId = null;
        task.StartedAt = null;
        task.CompletedAt = null;
        task.UpdatedAt = now;
    }

    private static MediaFormat CloneFormat(MediaFormat f) => new()
    {
        Id = f.Id, FormatId = f.FormatId, Label = f.Label, Width = f.Width, Height = f.Height, Fps = f.Fps,
        Extension = f.Extension, VideoCodec = f.VideoCodec, AudioCodec = f.AudioCodec,
        EstimatedSizeBytes = f.EstimatedSizeBytes, IsBest = f.IsBest
    };

    public async Task<DownloadTask?> SetFormatAsync(string taskId, MediaFormat format, CancellationToken ct = default)
    {
        if (format is null) return await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return null;
        if (task.Status == DownloadStatus.Downloading || task.Status == DownloadStatus.Completed)
            throw new InvalidOperationException("下载中或已下载完成的任务不能修改清晰度。");

        task.FormatSelector = string.IsNullOrWhiteSpace(format.Id) ? "best" : format.Id;
        task.FormatLabel = format.Label;
        task.Extension = format.Extension;
        task.VideoWidth = format.Width;
        task.VideoHeight = format.Height;
        task.EstimatedSizeBytes = format.EstimatedSizeBytes;
        task.UpdatedAt = DateTimeOffset.Now;
        await _store.UpdateAsync(task, ct).ConfigureAwait(false);
        Fire(task);
        return task;
    }

    public async Task<DownloadTask?> SetAudioFormatAsync(string taskId, string audioFormat, CancellationToken ct = default)
    {
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return null;
        if (task.Status == DownloadStatus.Completed || task.IsDownloading) return null;
        var fmt = AudioFormats.Normalize(audioFormat);
        if (task.MediaMode == MediaMode.Audio && AudioFormats.Normalize(task.AudioFormat) == fmt) return task;
        ApplyMode(task, MediaMode.Audio, fmt);
        task.UpdatedAt = DateTimeOffset.Now;
        await _store.UpdateAsync(task, ct).ConfigureAwait(false);
        Fire(task);
        return task;
    }

    public async Task SetThumbnailPathAsync(string taskId, string? thumbnailPath, CancellationToken ct = default)
    {
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return;
        if (string.Equals(task.ThumbnailPath, thumbnailPath, StringComparison.OrdinalIgnoreCase)) return;
        task.ThumbnailPath = thumbnailPath;
        task.UpdatedAt = DateTimeOffset.Now;
        await _store.UpdateAsync(task, ct).ConfigureAwait(false);
        Fire(task);
    }

    public async Task<DownloadTask?> GetTaskAsync(string taskId, CancellationToken ct = default)
    {
        try { return await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false); }
        catch (Exception ex) { _logger.Debug(ex, "读取下载任务失败 {Task}", taskId); return null; }
    }

    // ---------------- 单个下载 ----------------

    public async Task<DownloadTask?> DownloadTaskAsync(string taskId, CancellationToken ct = default)
    {
        try
        {
            await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return await _store.GetTaskAsync(taskId, CancellationToken.None).ConfigureAwait(false);
        }

        DownloadTask? task = null;
        try
        {
            task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
            if (task is null) return null;

            if (task.Status == DownloadStatus.Completed && FileExists(task.FilePath))
            {
                await EnsureVideoRecordAsync(task, null, CancellationToken.None).ConfigureAwait(false);
                return task;
            }
            if (task.Status == DownloadStatus.Completed)
            {
                task.FilePath = null;
                task.FileSizeBytes = 0;
                task.SourceVideoId = null;
            }

            _currentTaskId = taskId;
            var started = DateTimeOffset.Now;
            task.InQueue = true;
            task.Status = DownloadStatus.Downloading;
            task.Phase = "准备下载";
            task.ProgressPercent = 0;
            task.DownloadedBytes = null;
            task.TotalBytes = null;
            task.SpeedBps = null;
            task.EtaSeconds = null;
            task.ErrorMessage = null;
            task.ErrorDetail = null;
            task.StartedAt = started;
            task.CompletedAt = null;
            task.UpdatedAt = started;
            await _store.UpdateAsync(task, ct).ConfigureAwait(false);
            Fire(task);

            var dir = _cache.GetTaskDirectory(taskId);
            Directory.CreateDirectory(dir);

            var progress = new Progress<DownloadProgress>(p => OnProgress(task, p));
            DownloadResult result;
            try
            {
                result = await _resolver.DownloadAsync(new DownloadRequest
                {
                    TaskId = taskId,
                    Url = task.Url,
                    FormatSelector = task.FormatSelector,
                    OutputDirectory = dir,
                    MediaMode = task.MediaMode,
                    AudioFormat = task.AudioFormat
                }, progress, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return await MarkCancelledAsync(task).ConfigureAwait(false);
            }
            catch (OnlineMediaException ex)
            {
                return await MarkFailedAsync(task, ex.Kind, ex.Message, ex.Detail).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "下载出现未预期异常：任务 {Task}", taskId);
                return await MarkFailedAsync(task, OnlineErrorKind.Unknown, OnlineErrorMapper.DownloadFallback, ex.ToString()).ConfigureAwait(false);
            }

            // 下载完成 → 用 FFprobe 校验文件确实可读取；校验失败不得生成有效素材记录
            MediaInfo? probed = null;
            try
            {
                if (result is null || string.IsNullOrWhiteSpace(result.FilePath) || !File.Exists(result.FilePath))
                {
                    throw new OnlineMediaException(
                        OnlineErrorKind.MergeFailed,
                        "下载完成但未找到输出文件（音视频合并可能失败）。请检查 FFmpeg 是否可用后重试。",
                        "output file missing: " + result?.FilePath);
                }

                var info = new FileInfo(result.FilePath);
                if (info.Length <= 0)
                    throw new OnlineMediaException(OnlineErrorKind.Unknown, "下载的文件为空，请重试。", "empty output file: " + result.FilePath);

                try
                {
                    probed = await _analyzer.ProbeAsync(result.FilePath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new OnlineMediaException(OnlineErrorKind.Unknown, "下载完成但文件无法被 FFprobe 识别，可能不完整，请重试。", ex.ToString(), ex);
                }

                if (probed is null || (probed.DurationMs <= 0 && probed.Width <= 0 && !probed.HasAudio))
                    throw new OnlineMediaException(OnlineErrorKind.Unknown, "下载的文件校验失败：未检测到有效的媒体流，请重试。", "ffprobe returned empty media info");
            }
            catch (OperationCanceledException)
            {
                return await MarkCancelledAsync(task).ConfigureAwait(false);
            }
            catch (OnlineMediaException ex)
            {
                TryDeleteFile(result?.FilePath);
                return await MarkFailedAsync(task, ex.Kind, ex.Message, ex.Detail).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                TryDeleteFile(result?.FilePath);
                return await MarkFailedAsync(task, OnlineErrorKind.Unknown, "下载的文件校验失败，请重试。", ex.ToString()).ConfigureAwait(false);
            }

            // 校验通过：把下载文件重命名为视频标题（作为后续片段命名的「原视频名称」）
            var finalPath = result!.FilePath;
            try
            {
                var dirPath = Path.GetDirectoryName(finalPath);
                var ext = Path.GetExtension(finalPath);
                if (string.IsNullOrWhiteSpace(ext)) ext = ".mp4";
                if (!string.IsNullOrWhiteSpace(dirPath))
                {
                    var baseName = OnlineFileName.SanitizeBaseName(task.Title, task.RemoteId);
                    var desired = Path.Combine(dirPath, baseName + ext.ToLowerInvariant());
                    if (!string.Equals(Path.GetFullPath(desired), Path.GetFullPath(finalPath), StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(desired)) File.Delete(desired);
                        File.Move(finalPath, desired);
                        finalPath = desired;
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug(ex, "按标题重命名下载文件失败，保留 yt-dlp 原始文件名：{Task}", task.Id);
                finalPath = result.FilePath;
            }

            // 标记完成、创建统一本地媒体任务
            var now = DateTimeOffset.Now;
            task.FilePath = Path.GetFullPath(finalPath);
            task.FileSizeBytes = new FileInfo(task.FilePath).Length;
            if (task.DurationMs <= 0) task.DurationMs = probed.DurationMs;
            task.Status = DownloadStatus.Completed;
            task.ProgressPercent = 100;
            task.DownloadedBytes = task.FileSizeBytes;
            task.TotalBytes = task.FileSizeBytes;
            task.SpeedBps = null;
            task.EtaSeconds = null;
            task.Phase = "下载完成";
            task.ErrorMessage = null;
            task.ErrorDetail = null;
            task.CompletedAt = now;
            task.UpdatedAt = now;

            await EnsureVideoRecordAsync(task, probed, CancellationToken.None).ConfigureAwait(false);
            await _store.UpdateAsync(task, CancellationToken.None).ConfigureAwait(false);
            Fire(task);

            CleanupTaskDirectory(dir, task.FilePath);
            await EnforceCacheLimitAsync().ConfigureAwait(false);

            _logger.Information("任务完成：{Task} 《{Title}》 → {File}（{Size}）", task.Id, task.Title, task.FilePath, MediaFormat.FormatBytes(task.FileSizeBytes));
            return task;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "下载任务异常：{Task}", taskId);
            if (task is not null && task.Status == DownloadStatus.Downloading)
                return await MarkFailedAsync(task, OnlineErrorKind.Unknown, OnlineErrorMapper.DownloadFallback, ex.ToString()).ConfigureAwait(false);
            return task;
        }
        finally
        {
            if (_currentTaskId == taskId) _currentTaskId = null;
            _downloadLock.Release();
        }
    }

    private void OnProgress(DownloadTask task, DownloadProgress p)
    {
        if (task.Status != DownloadStatus.Downloading) return;
        task.Phase = string.IsNullOrWhiteSpace(p.Phase) ? "正在下载" : p.Phase;
        if (p.DownloadedBytes.HasValue) task.DownloadedBytes = p.DownloadedBytes;
        if (p.TotalBytes is > 0) task.TotalBytes = p.TotalBytes;
        else if (task.TotalBytes is null && p.TotalBytes.HasValue) task.TotalBytes = p.TotalBytes;
        task.SpeedBps = p.SpeedBps;
        task.EtaSeconds = p.EtaSeconds;
        if (p.Phase is "正在合并音视频…" or "正在转换音频…") task.ProgressPercent = 100;
        else task.ProgressPercent = double.IsNaN(p.Percent) ? task.ProgressPercent : Math.Clamp(p.Percent, 0, 100);
        task.UpdatedAt = DateTimeOffset.Now;
        Fire(task);

        var tick = Environment.TickCount64;
        if (tick - _lastPersistTick >= 1000)
        {
            _lastPersistTick = tick;
            var snapshot = task.Clone();
            _ = PersistQuietlyAsync(snapshot);
        }
    }

    private async Task PersistQuietlyAsync(DownloadTask snapshot)
    {
        try
        {
            await _store.UpdateAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "持久化下载进度失败（忽略）：{Task}", snapshot.Id);
        }
    }

    private async Task<DownloadTask> MarkCancelledAsync(DownloadTask task)
    {
        task.Status = DownloadStatus.Cancelled;
        task.Phase = "已取消";
        task.ErrorMessage = "下载已取消，可稍后点击「重试」继续下载。";
        task.ErrorDetail = null;
        task.SpeedBps = null;
        task.EtaSeconds = null;
        task.UpdatedAt = DateTimeOffset.Now;
        try { await _store.UpdateAsync(task, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger.Warning(ex, "保存取消状态失败：{Task}", task.Id); }
        Fire(task);
        _logger.Information("任务已取消（保留临时文件以便续传）：{Task}", task.Id);
        return task;
    }

    private async Task<DownloadTask> MarkFailedAsync(DownloadTask task, OnlineErrorKind kind, string? message, string? detail)
    {
        var friendly = message;
        // 只有未给出明确友好文案（为空或兜底文案）时，才尝试从原始日志重新归类，
        // 避免把「FFprobe 校验失败」这类明确提示误覆盖成「音视频合并失败」。
        bool needsMapping = kind == OnlineErrorKind.Unknown &&
                            (string.IsNullOrWhiteSpace(message) || message == OnlineErrorMapper.DownloadFallback);
        if (needsMapping && !string.IsNullOrWhiteSpace(detail))
        {
            var (mapped, mappedKind) = OnlineErrorMapper.Map(detail, downloadPhase: true, task.Platform);
            if (!string.IsNullOrWhiteSpace(mapped) && mappedKind != OnlineErrorKind.Unknown)
            {
                friendly = mapped;
                kind = mappedKind;
            }
        }
        if (string.IsNullOrWhiteSpace(friendly)) friendly = OnlineErrorMapper.DownloadFallback;

        task.Status = DownloadStatus.Failed;
        task.Phase = "下载失败";
        task.ErrorMessage = friendly;
        task.ErrorDetail = Truncate(detail, 8000);
        task.SpeedBps = null;
        task.EtaSeconds = null;
        task.UpdatedAt = DateTimeOffset.Now;

        try { await _store.UpdateAsync(task, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _logger.Warning(ex, "保存失败状态失败：{Task}", task.Id); }
        Fire(task);
        _logger.Warning("任务失败：{Task} · {Kind} · {Message}\n{Detail}", task.Id, kind, friendly, detail);
        return task;
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return text.Length <= max ? text : text[..max] + "…";
    }

    // ---------------- 顺序下载队列 ----------------

    public async Task<int> DownloadPendingAsync(CancellationToken ct = default)
    {
        var tasks = await _store.GetTasksAsync(includeRemoved: false, ct).ConfigureAwait(false);
        var completed = 0;
        foreach (var task in tasks)
        {
            if (ct.IsCancellationRequested) break;
            if (task.Status == DownloadStatus.Completed && FileExists(task.FilePath)) continue;
            var updated = await DownloadTaskAsync(task.Id, ct).ConfigureAwait(false);
            if (updated is null) continue;
            if (updated.Status == DownloadStatus.Completed) completed++;
            if (updated.Status == DownloadStatus.Cancelled) break;
        }
        return completed;
    }

    public async Task<DownloadTask?> RetryAsync(string taskId, CancellationToken ct = default)
    {
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return null;
        if (task.Status == DownloadStatus.Completed && FileExists(task.FilePath)) return task;

        if (!task.InQueue)
        {
            task.InQueue = true;
            task.SortOrder = await _store.GetNextSortOrderAsync(ct).ConfigureAwait(false);
            task.UpdatedAt = DateTimeOffset.Now;
            await _store.UpdateAsync(task, ct).ConfigureAwait(false);
        }
        return await DownloadTaskAsync(taskId, ct).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string taskId, CancellationToken ct = default)
    {
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is null) return;

        if (_currentTaskId == taskId)
        {
            _resolver.CancelDownload();
            await _downloadLock.WaitAsync(ct).ConfigureAwait(false);
            _downloadLock.Release();
            task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
            if (task is null) return;
        }

        task.UpdatedAt = DateTimeOffset.Now;
        if (task.Status == DownloadStatus.Completed && FileExists(task.FilePath))
        {
            // 已完成的保留缓存文件与记录（移出队列，之后若仍被粗剪项目引用也会被保护）
            task.InQueue = false;
            await _store.UpdateAsync(task, ct).ConfigureAwait(false);
            Fire(task);
            await EnforceCacheLimitAsync().ConfigureAwait(false);
            _logger.Information("任务移出队列（保留缓存）：{Task}", taskId);
            return;
        }

        task.InQueue = false;
        await _store.UpdateAsync(task, ct).ConfigureAwait(false);
        Fire(task);
        await _cache.CleanupTaskFilesAsync(taskId, ct).ConfigureAwait(false);
        _logger.Information("任务移出队列并清理文件：{Task}", taskId);
    }

    public void CancelCurrentDownload()
    {
        if (_currentTaskId is null) return;
        try { _resolver.CancelDownload(); }
        catch (Exception ex) { _logger.Debug(ex, "取消下载时出现异常（忽略）"); }
    }

    // ---------------- 启动恢复 ----------------

    public async Task<int> RecoverAsync(CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.Now;
        var affected = await _store.RecoverInterruptedAsync(now, ct).ConfigureAwait(false);
        if (affected > 0)
            _logger.Warning("启动恢复：{Count} 个下载任务上次被意外中断，已标记为可重试", affected);

        var tasks = await _store.GetTasksAsync(includeRemoved: false, ct).ConfigureAwait(false);
        foreach (var task in tasks)
        {
            if (task.Status != DownloadStatus.Completed) continue;
            if (FileExists(task.FilePath)) continue;
            task.Status = DownloadStatus.Failed;
            task.Phase = "缓存文件丢失";
            task.ErrorMessage = "缓存文件已被删除或移动，请重新下载。";
            task.FilePath = null;
            task.FileSizeBytes = 0;
            task.ProgressPercent = 0;
            task.CompletedAt = null;
            task.UpdatedAt = now;
            await _store.UpdateAsync(task, ct).ConfigureAwait(false);
            affected++;
            _logger.Warning("启动校验：任务 {Task} 标记为完成但缓存文件不存在，已置为失败待重试", task.Id);
        }
        return affected;
    }

    // ---------------- 统一本地媒体任务 ----------------

    /// <summary>下载校验通过后创建/关联统一本地媒体记录（source = online），不覆盖已有的片段、状态与播放进度。</summary>
    private async Task EnsureVideoRecordAsync(DownloadTask task, MediaInfo? probed, CancellationToken ct)
    {
        if (!FileExists(task.FilePath)) return;
        try
        {
            var path = Path.GetFullPath(task.FilePath!);
            VideoItem? video = await _repo.GetVideoByPathAsync(path, ct).ConfigureAwait(false);
            if (video is null && !string.IsNullOrWhiteSpace(task.SourceVideoId))
                video = await _repo.GetVideoAsync(task.SourceVideoId, ct).ConfigureAwait(false);

            if (probed is null)
            {
                try { probed = await _analyzer.ProbeAsync(path, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Warning(ex, "补充探测在线视频信息失败：{File}", path); }
            }

            var fi = new FileInfo(path);
            if (video is null)
            {
                var online = await _repo.GetVideosAsync(VideoSource.Online, ct).ConfigureAwait(false);
                var nextIndex = online.Count == 0 ? 0 : online.Max(v => v.SortIndex) + 1;
                video = new VideoItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    Source = VideoSource.Online,
                    SortIndex = nextIndex,
                    Status = VideoStatus.Pending
                };
                ApplyVideoFields(video, task, probed, fi);
                await _repo.AddVideoAsync(video, ct).ConfigureAwait(false);
                _logger.Information("已创建统一本地媒体任务：{Video} · {File}", video.Id, video.FileName);
            }
            else
            {
                ApplyVideoFields(video, task, probed, fi);
                await _repo.UpdateVideoAsync(video, ct).ConfigureAwait(false);
            }
            task.SourceVideoId = video.Id;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "创建/更新在线视频素材记录失败：任务 {Task}", task.Id);
        }
    }

    private static void ApplyVideoFields(VideoItem video, DownloadTask task, MediaInfo? probed, FileInfo fi)
    {
        video.FilePath = fi.FullName;
        video.FileName = fi.Name;
        video.BaseName = Path.GetFileNameWithoutExtension(fi.Name);
        video.Extension = fi.Extension;
        video.FileSizeBytes = fi.Length;
        video.Source = VideoSource.Online;
        video.OnlineTaskId = task.Id;
        video.Platform = task.Platform.ToKey();
        video.ErrorMessage = null;
        video.UpdatedAt = DateTimeOffset.Now;
        if (probed is not null)
        {
            if (probed.DurationMs > 0) video.DurationMs = probed.DurationMs;
            if (probed.IsAudioOnly)
            {
                // 仅音频素材：不保留任何视频流信息，粗剪页会走音频播放器与波形
                video.VideoCodec = null;
                video.Width = 0;
                video.Height = 0;
                video.AvgFps = 0;
                video.NominalFps = 0;
                video.IsVfr = false;
            }
            if (!string.IsNullOrWhiteSpace(probed.VideoCodec)) video.VideoCodec = probed.VideoCodec;
            if (!string.IsNullOrWhiteSpace(probed.AudioCodec)) video.AudioCodec = probed.AudioCodec;
            if (probed.Width > 0) video.Width = probed.Width;
            if (probed.Height > 0) video.Height = probed.Height;
            if (probed.AvgFps > 0) video.AvgFps = probed.AvgFps;
            if (probed.NominalFps > 0) video.NominalFps = probed.NominalFps;
            video.IsVfr = probed.IsVfr;
        }
    }

    // ---------------- 辅助 ----------------

    private async Task EnforceCacheLimitAsync()
    {
        try
        {
            var settings = await _settings.LoadAsync(CancellationToken.None).ConfigureAwait(false);
            if (settings.CacheMaxSizeMb > 0)
                await _cache.EnforceLimitAsync(settings.CacheMaxSizeMb * 1024L * 1024L, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "缓存容量限制检查失败（忽略）");
        }
    }

    private void Fire(DownloadTask task)
    {
        try { TaskChanged?.Invoke(task.Clone()); }
        catch (Exception ex) { _logger.Debug(ex, "TaskChanged 处理器异常（忽略）"); }
    }

    private static bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* ignore */ }
    }

    private void CleanupTaskDirectory(string directory, string keepFilePath)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            var keep = Path.GetFullPath(keepFilePath);
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                if (string.Equals(Path.GetFullPath(file), keep, StringComparison.OrdinalIgnoreCase)) continue;
                TryDeleteFile(file);
            }
            foreach (var sub in Directory.GetDirectories(directory))
            {
                try { if (!Directory.EnumerateFileSystemEntries(sub).Any()) Directory.Delete(sub); }
                catch { /* ignore */ }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "清理任务临时文件失败（忽略）：{Dir}", directory);
        }
    }
}
