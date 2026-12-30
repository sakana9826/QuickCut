using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public sealed record LocalTaskSyncResult(ProjectTask Task, IReadOnlyList<VideoItem> Videos, int AddedCount, int RemovedCount);

/// <summary>
/// 本地文件夹任务的创建 / 扫描同步：每个任务拥有独立的视频集合（videos.task_id），
/// 互不干扰，也不会清空其他未完成任务；旧版单一本地项目（videos.task_id 为空）继续由 ProjectSyncService 管理。
/// </summary>
public sealed class LocalTaskService
{
    private readonly IQuickCutRepository _repo;
    private readonly VideoScanner _scanner;

    public LocalTaskService(IQuickCutRepository repo, VideoScanner scanner)
    {
        _repo = repo;
        _scanner = scanner;
    }

    /// <summary>按输入文件夹找到已有未放弃任务并更新其输出目录 / 递归选项；没有则新建一个等待处理的任务。</summary>
    public async Task<ProjectTask> EnsureTaskAsync(string inputDirectory, string outputDirectory, bool recursive, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(inputDirectory);
        var output = PathSafety.NormalizeDirectory(outputDirectory);

        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        var now = DateTimeOffset.Now;
        var tasks = await _repo.GetTasksAsync(ct);
        var existing = tasks.FirstOrDefault(t =>
            t.TaskType == ProjectTaskType.LocalFolder &&
            t.Status != ProjectTaskStatus.Abandoned &&
            !string.IsNullOrWhiteSpace(t.Source) &&
            PathSafety.AreSameDirectory(t.Source, input));
        if (existing is not null)
        {
            existing.OutputDirectory = output;
            existing.Recursive = recursive;
            existing.UpdatedAt = now;
            existing.LastAccessedAt = now;
            if (existing.Status is ProjectTaskStatus.Abandoned or ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed)
                existing.Status = ProjectTaskStatus.Waiting;
            await _repo.UpsertTaskAsync(existing, ct);
            return existing;
        }

        var name = BuildTaskName(input);
        var task = new ProjectTask
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            TaskType = ProjectTaskType.LocalFolder,
            MediaType = MediaMode.Video,
            Source = input,
            OutputDirectory = output,
            Recursive = recursive,
            Status = ProjectTaskStatus.Waiting,
            CreatedAt = now,
            UpdatedAt = now,
            LastAccessedAt = now
        };
        await _repo.UpsertTaskAsync(task, ct);
        return task;
    }

    private static string BuildTaskName(string input)
    {
        var trimmed = input.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    /// <summary>扫描任务输入文件夹并与任务内视频合并：保留已有进度/片段/编号，移除已不存在的文件，新增新文件。</summary>
    public async Task<LocalTaskSyncResult> SyncTaskAsync(ProjectTask task, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(task.Source);
        var output = PathSafety.NormalizeDirectory(task.OutputDirectory);
        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");
        Directory.CreateDirectory(output);

        var scanned = _scanner.Scan(input, task.Recursive);
        var existing = (await _repo.GetVideosByTaskAsync(task.Id, ct)).ToList();

        var scannedSet = new HashSet<string>(scanned.Select(PathSafety.NormalizeDirectory), StringComparer.OrdinalIgnoreCase);
        var removedIds = existing
            .Where(v => !scannedSet.Contains(PathSafety.NormalizeDirectory(v.FilePath)))
            .Select(v => v.Id)
            .ToList();
        if (removedIds.Count > 0)
            await _repo.DeleteVideosAsync(removedIds, ct);

        var keptById = existing
            .Where(v => !removedIds.Contains(v.Id))
            .ToDictionary(v => PathSafety.NormalizeDirectory(v.FilePath), StringComparer.OrdinalIgnoreCase);

        int added = 0;
        var resultVideos = new List<VideoItem>(scanned.Count);
        for (int i = 0; i < scanned.Count; i++)
        {
            var path = scanned[i];
            var normalized = PathSafety.NormalizeDirectory(path);
            var fileName = Path.GetFileName(path);
            if (keptById.TryGetValue(normalized, out var video))
            {
                var fi = new FileInfo(path);
                video.FileName = fileName;
                video.BaseName = Path.GetFileNameWithoutExtension(path);
                video.Extension = Path.GetExtension(path).ToLowerInvariant();
                video.SortIndex = i;
                video.TaskId = task.Id;
                if (fi.Exists) video.FileSizeBytes = fi.Length;
                video.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateVideoAsync(video, ct);
                resultVideos.Add(video);
            }
            else
            {
                var fi = new FileInfo(path);
                var created = new VideoItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FilePath = path,
                    FileName = fileName,
                    BaseName = Path.GetFileNameWithoutExtension(path),
                    Extension = Path.GetExtension(path).ToLowerInvariant(),
                    SortIndex = i,
                    FileSizeBytes = fi.Exists ? fi.Length : 0,
                    Status = VideoStatus.Pending,
                    NextClipNumber = 1,
                    Source = VideoSource.Local,
                    TaskId = task.Id
                };
                await _repo.AddVideoAsync(created, ct);
                resultVideos.Add(created);
                added++;
            }
        }

        resultVideos = resultVideos.OrderBy(v => v.SortIndex).ToList();
        if (!string.IsNullOrEmpty(task.CurrentItemId) && resultVideos.All(v => v.Id != task.CurrentItemId))
            task.CurrentItemId = null;

        task = await ApplyComputedStateAsync(task, resultVideos, ct);
        return new LocalTaskSyncResult(task, resultVideos, added, removedIds.Count);
    }

    /// <summary>
    /// 放弃整个本地任务：删除未导出的片段记录与没有已导出片段的视频记录，保留已成功导出的片段记录与磁盘文件，
    /// 任务标记为「已放弃」。绝不删除原始视频文件与已导出文件。
    /// 返回 (保留的已导出片段数, 移除的视频数)。
    /// </summary>
    public async Task<(int KeptExported, int RemovedVideos)> AbandonTaskAsync(string taskId, CancellationToken ct = default)
    {
        var task = await _repo.GetTaskAsync(taskId, ct);
        if (task is null) return (0, 0);
        var videos = await _repo.GetVideosByTaskAsync(taskId, ct);
        int keptExported = 0, removedVideos = 0;

        foreach (var video in videos)
        {
            var clips = await _repo.GetClipsAsync(video.Id, ct);
            var exported = clips.Where(c => c.ExportStatus == ClipExportStatus.Exported).ToList();
            foreach (var clip in clips.Where(c => c.ExportStatus != ClipExportStatus.Exported))
            {
                await _repo.DeleteClipAsync(clip.Id, ct);
                if (!string.IsNullOrEmpty(clip.ThumbnailPath))
                {
                    try { if (File.Exists(clip.ThumbnailPath)) File.Delete(clip.ThumbnailPath); } catch { /* 忽略 */ }
                }
            }
            keptExported += exported.Count;
            if (exported.Count == 0)
            {
                await _repo.DeleteVideosAsync(new[] { video.Id }, ct);
                removedVideos++;
            }
            else
            {
                video.Status = VideoStatus.Completed;
                video.InPointMs = null;
                video.OutPointMs = null;
                video.ErrorMessage = null;
                video.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateVideoAsync(video, ct);
            }
        }

        task.Status = ProjectTaskStatus.Abandoned;
        task.CurrentItemId = null;
        task.LastError = null;
        task.UpdatedAt = DateTimeOffset.Now;
        task.LastAccessedAt = DateTimeOffset.Now;
        await _repo.UpsertTaskAsync(task, ct);
        return (keptExported, removedVideos);
    }

    /// <summary>重新计算任务进度 / 状态并写回数据库。</summary>
    public async Task<ProjectTask> RefreshStatsAsync(string taskId, CancellationToken ct = default)
    {
        var task = await _repo.GetTaskAsync(taskId, ct) ?? throw new InvalidOperationException("任务不存在：" + taskId);
        var videos = await _repo.GetVideosByTaskAsync(taskId, ct);
        return await ApplyComputedStateAsync(task, videos, ct);
    }

    /// <summary>根据任务内视频状态计算进度与状态（不改变「正在粗剪 / 正在导出」等运行中状态，除非已经全部处理完成）。</summary>
    private async Task<ProjectTask> ApplyComputedStateAsync(ProjectTask task, IReadOnlyList<VideoItem> videos, CancellationToken ct)
    {
        int total = videos.Count;
        int done = videos.Count(v => v.Status is VideoStatus.Completed or VideoStatus.CompletedWithErrors);
        bool anyErrors = videos.Any(v => v.Status == VideoStatus.CompletedWithErrors);
        task.Progress = total > 0 ? Math.Round(done * 100.0 / total, 1) : 0;

        if (task.Status == ProjectTaskStatus.Abandoned)
        {
            // 已放弃的任务不自动改回其他状态
        }
        else if (total == 0)
        {
            // 任务内视频全部被移除：标记为已放弃（保留任务记录以便用户看到）
            if (task.Status != ProjectTaskStatus.Waiting)
                task.Status = ProjectTaskStatus.Abandoned;
        }
        else if (done == total)
        {
            task.Status = anyErrors ? ProjectTaskStatus.ExportFailed : ProjectTaskStatus.Completed;
        }
        else if (task.Status is ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed)
        {
            // 之前已完成，但重扫后加入了新视频：回到待继续
            task.Status = ProjectTaskStatus.Paused;
        }

        task.UpdatedAt = DateTimeOffset.Now;
        await _repo.UpsertTaskAsync(task, ct);
        return task;
    }
}
