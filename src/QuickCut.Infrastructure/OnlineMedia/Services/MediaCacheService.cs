using Serilog;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Infrastructure;

namespace QuickCut.Infrastructure.OnlineMedia.Services;

/// <summary>
/// 下载缓存管理。约定：只要文件仍被队列中的任务或任何在线粗剪项目（videos, source=online）引用，
/// 就绝不自动删除；只有已移出队列且无人引用的缓存、失效缩略图与临时文件才会被清理。
/// </summary>
public sealed class MediaCacheService : IMediaCacheService
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    private readonly AppPaths _paths;
    private readonly IOnlineTaskStore _store;
    private readonly IQuickCutRepository _repo;
    private readonly ILogger _logger;

    public MediaCacheService(AppPaths paths, IOnlineTaskStore store, IQuickCutRepository repo, ILogger logger)
    {
        _paths = paths;
        _store = store;
        _repo = repo;
        _logger = logger;
    }

    public string DownloadsDirectory => _paths.CacheDownloadsDirectory;
    public string ThumbnailsDirectory => _paths.CacheThumbnailsDirectory;
    public string TempDirectory => _paths.CacheTempDirectory;

    public string GetTaskDirectory(string taskId)
    {
        var safe = new string((taskId ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safe.Length == 0) safe = "task";
        return Path.Combine(DownloadsDirectory, safe);
    }

    public string GetThumbnailPath(string taskId, string? extension = null)
    {
        var safe = new string((taskId ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        if (safe.Length == 0) safe = "task";
        var ext = string.IsNullOrWhiteSpace(extension) ? ".jpg" : (extension.StartsWith('.') ? extension : "." + extension);
        return Path.Combine(ThumbnailsDirectory, safe + SafeExtension(ext));
    }

    private static string SafeExtension(string ext)
    {
        var cleaned = new string(ext.Where(c => char.IsLetterOrDigit(c) || c == '.').ToArray());
        return string.IsNullOrWhiteSpace(cleaned) || cleaned == "." ? ".jpg" : cleaned.ToLowerInvariant();
    }

    public async Task<CacheUsage> GetUsageAsync(CancellationToken ct = default)
    {
        var snapshot = await BuildProtectionAsync(ct).ConfigureAwait(false);
        long downloads = 0, thumbs = 0, temp = 0, unused = 0;
        int fileCount = 0, unusedCount = 0;

        foreach (var file in SafeEnumerateFiles(DownloadsDirectory))
        {
            var len = TryLength(file);
            downloads += len;
            fileCount++;
            if (!snapshot.IsProtectedFile(file))
            {
                unused += len;
                unusedCount++;
            }
        }

        foreach (var file in SafeEnumerateFiles(ThumbnailsDirectory))
        {
            var len = TryLength(file);
            thumbs += len;
            fileCount++;
            if (!snapshot.IsProtectedFile(file))
            {
                unused += len;
                unusedCount++;
            }
        }

        foreach (var file in SafeEnumerateFiles(TempDirectory))
        {
            temp += TryLength(file);
            fileCount++;
        }

        return new CacheUsage
        {
            DownloadsBytes = downloads,
            ThumbnailsBytes = thumbs,
            TempBytes = temp,
            UnusedBytes = unused,
            FileCount = fileCount,
            TaskCount = snapshot.InQueueTaskIds.Count,
            UnusedFileCount = unusedCount
        };
    }

    public async Task<CacheCleanupResult> CleanupUnusedAsync(CancellationToken ct = default)
    {
        var snapshot = await BuildProtectionAsync(ct).ConfigureAwait(false);
        var deleted = DeleteUnused(snapshot, long.MaxValue, ct);
        int deletedTasks = 0;

        // 已移出队列且缓存已被清理的记录：删除下载记录
        foreach (var task in snapshot.AllTasks)
        {
            if (task.InQueue) continue;
            if (snapshot.InQueueTaskIds.Contains(task.Id)) continue;
            var dir = GetTaskDirectory(task.Id);
            var hasDir = Directory.Exists(dir) && SafeEnumerateFiles(dir).Any();
            var hasFile = !string.IsNullOrWhiteSpace(task.FilePath) && File.Exists(task.FilePath);
            var referenced = snapshot.ReferencedVideoPaths.Contains(Normalize(task.FilePath));
            if (!hasDir && !hasFile && !referenced)
            {
                try
                {
                    await _store.DeleteAsync(task.Id, ct).ConfigureAwait(false);
                    deletedTasks++;
                }
                catch (Exception ex)
                {
                    _logger.Warning(ex, "清理下载记录失败 {TaskId}", task.Id);
                }
            }
        }

        var usage = await GetUsageAsync(ct).ConfigureAwait(false);
        return new CacheCleanupResult
        {
            FreedBytes = deleted.FreedBytes,
            DeletedFiles = deleted.DeletedFiles,
            DeletedTasks = deletedTasks,
            RemainingBytes = usage.TotalBytes
        };
    }

    public async Task CleanupTaskFilesAsync(string taskId, CancellationToken ct = default)
    {
        var task = await _store.GetTaskAsync(taskId, ct).ConfigureAwait(false);
        if (task is { InQueue: true }) return;

        var snapshot = await BuildProtectionAsync(ct).ConfigureAwait(false);
        if (snapshot.InQueueTaskIds.Contains(taskId) || snapshot.ReferencedTaskIds.Contains(taskId)) return;

        var dir = GetTaskDirectory(taskId);
        if (Directory.Exists(dir))
        {
            foreach (var file in SafeEnumerateFiles(dir))
            {
                TryDeleteFile(file);
            }
            TryDeleteEmptyDirectory(dir);
        }

        foreach (var thumb in SafeEnumerateFiles(ThumbnailsDirectory))
        {
            var stem = Path.GetFileNameWithoutExtension(thumb);
            if (string.Equals(stem, taskId, StringComparison.OrdinalIgnoreCase))
                TryDeleteFile(thumb);
        }

        if (task is { InQueue: false } && string.IsNullOrWhiteSpace(task.FilePath) == false)
        {
            // 下载未完成的任务被移出队列：直接删除记录；已完成的保留作为缓存记录
            if (task.Status != DownloadStatus.Completed)
            {
                try { await _store.DeleteAsync(taskId, ct).ConfigureAwait(false); }
                catch (Exception ex) { _logger.Warning(ex, "删除下载任务记录失败 {TaskId}", taskId); }
            }
        }
    }

    public async Task<CacheCleanupResult> EnforceLimitAsync(long maxBytes, CancellationToken ct = default)
    {
        if (maxBytes <= 0) return new CacheCleanupResult();

        var snapshot = await BuildProtectionAsync(ct).ConfigureAwait(false);
        var usage = await GetUsageAsync(ct).ConfigureAwait(false);
        if (usage.TotalBytes <= maxBytes) return new CacheCleanupResult();

        // 超出的部分只从未被引用的文件里回收（按最旧优先），仍被引用的文件绝不删除
        long mustFree = usage.TotalBytes - maxBytes;
        var result = DeleteUnused(snapshot, mustFree, ct);
        var after = await GetUsageAsync(ct).ConfigureAwait(false);
        if (result.DeletedFiles > 0)
            _logger.Information("缓存超限清理：上限 {Max} 字节，释放 {Freed} 字节，删除 {Files} 个文件，剩余 {Remaining} 字节",
                maxBytes, result.FreedBytes, result.DeletedFiles, after.TotalBytes);
        return new CacheCleanupResult
        {
            FreedBytes = result.FreedBytes,
            DeletedFiles = result.DeletedFiles,
            DeletedTasks = 0,
            RemainingBytes = after.TotalBytes
        };
    }

    private CacheCleanupResult DeleteUnused(ProtectionSnapshot snapshot, long mustFreeBytes, CancellationToken ct)
    {
        long freed = 0;
        int deleted = 0;
        bool needStop = false;

        // 候选：未受保护的下载缓存与缩略图（最旧优先），之后是临时文件
        var candidates = new List<FileInfo>();
        foreach (var file in SafeEnumerateFiles(DownloadsDirectory))
        {
            if (ct.IsCancellationRequested) break;
            if (snapshot.IsProtectedFile(file)) continue;
            try { candidates.Add(new FileInfo(file)); } catch { /* ignore */ }
        }
        foreach (var file in SafeEnumerateFiles(ThumbnailsDirectory))
        {
            if (ct.IsCancellationRequested) break;
            if (snapshot.IsProtectedFile(file)) continue;
            try { candidates.Add(new FileInfo(file)); } catch { /* ignore */ }
        }
        candidates.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));

        foreach (var fi in candidates)
        {
            if (ct.IsCancellationRequested || needStop) break;
            var len = fi.Exists ? fi.Length : 0;
            var path = fi.FullName;
            if (!TryDeleteFile(path)) continue;
            freed += len;
            deleted++;
            if (mustFreeBytes != long.MaxValue && freed >= mustFreeBytes) needStop = true;
        }

        // 临时文件：只清 5 分钟之前的，避免误删正在进行的工具更新临时文件
        var tempCutoff = DateTime.UtcNow.AddMinutes(-5);
        foreach (var file in SafeEnumerateFiles(TempDirectory))
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTimeUtc > tempCutoff) continue;
                var len = fi.Length;
                if (!TryDeleteFile(file)) continue;
                freed += len;
                deleted++;
                if (mustFreeBytes != long.MaxValue && freed >= mustFreeBytes) break;
            }
            catch
            {
                // ignore
            }
        }

        // 删除空的下载目录
        try
        {
            if (Directory.Exists(DownloadsDirectory))
            {
                foreach (var dir in Directory.GetDirectories(DownloadsDirectory))
                    TryDeleteEmptyDirectory(dir);
            }
        }
        catch
        {
            // ignore
        }

        return new CacheCleanupResult { FreedBytes = freed, DeletedFiles = deleted, RemainingBytes = 0 };
    }

    private async Task<ProtectionSnapshot> BuildProtectionAsync(CancellationToken ct)
    {
        var snapshot = new ProtectionSnapshot { ThumbnailsRoot = Normalize(ThumbnailsDirectory) };
        var tasks = await _store.GetTasksAsync(includeRemoved: true, ct).ConfigureAwait(false);
        snapshot.AllTasks = tasks.ToList();

        foreach (var task in tasks)
        {
            if (!task.InQueue) continue;
            snapshot.InQueueTaskIds.Add(task.Id);
            snapshot.ProtectedDirectories.Add(Normalize(GetTaskDirectory(task.Id)));
            if (!string.IsNullOrWhiteSpace(task.FilePath)) snapshot.ProtectedFiles.Add(Normalize(task.FilePath));
            if (!string.IsNullOrWhiteSpace(task.ThumbnailPath)) snapshot.ProtectedFiles.Add(Normalize(task.ThumbnailPath));
        }

        IReadOnlyList<VideoItem> videos;
        try
        {
            videos = await _repo.GetVideosAsync(VideoSource.Online, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取在线视频记录失败，缓存保护保守处理为全部保留");
            snapshot.ProtectAll = true;
            return snapshot;
        }

        foreach (var video in videos)
        {
            if (string.IsNullOrWhiteSpace(video.FilePath)) continue;
            snapshot.ReferencedVideoPaths.Add(Normalize(video.FilePath));
            snapshot.ProtectedFiles.Add(Normalize(video.FilePath));
            if (!string.IsNullOrWhiteSpace(video.OnlineTaskId))
                snapshot.ReferencedTaskIds.Add(video.OnlineTaskId);
            // 视频文件位于下载缓存目录时，保护它所在的整个任务目录
            if (_paths.IsInsideCache(video.FilePath))
            {
                var dir = Path.GetDirectoryName(video.FilePath);
                if (!string.IsNullOrWhiteSpace(dir)) snapshot.ProtectedDirectories.Add(Normalize(dir));
            }
        }

        return snapshot;
    }

    private static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string dir)
    {
        if (!Directory.Exists(dir)) yield break;
        IEnumerable<string> files;
        try { files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories); }
        catch { yield break; }
        foreach (var file in files) yield return file;
    }

    private static long TryLength(string file)
    {
        try { return new FileInfo(file).Length; }
        catch { return 0; }
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TryDeleteEmptyDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (var sub in Directory.GetDirectories(dir)) TryDeleteEmptyDirectory(sub);
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch
        {
            // ignore
        }
    }

    private sealed class ProtectionSnapshot
    {
        public List<DownloadTask> AllTasks { get; set; } = new();
        public HashSet<string> InQueueTaskIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ReferencedTaskIds { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> ProtectedDirectories { get; } = new(PathComparer);
        public HashSet<string> ProtectedFiles { get; } = new(PathComparer);
        public HashSet<string> ReferencedVideoPaths { get; } = new(PathComparer);
        public bool ProtectAll { get; set; }
        public string ThumbnailsRoot { get; set; } = "";

        public bool IsProtectedFile(string file)
        {
            if (ProtectAll) return true;
            var full = Normalize(file);
            if (ProtectedFiles.Contains(full)) return true;
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrWhiteSpace(dir) && ProtectedDirectories.Contains(dir)) return true;
            // 缩略图：文件名（去扩展名）对应的任务仍被队列或在线项目引用时保护
            var parent = Normalize(Path.GetDirectoryName(full));
            if (string.Equals(parent, ThumbnailsRoot, StringComparison.OrdinalIgnoreCase))
            {
                var stem = Path.GetFileNameWithoutExtension(full);
                if (InQueueTaskIds.Contains(stem) || ReferencedTaskIds.Contains(stem)) return true;
            }
            return false;
        }
    }
}
