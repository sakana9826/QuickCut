using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public sealed record LocalTaskSyncResult(ProjectTask Task, IReadOnlyList<VideoItem> Videos, int AddedCount, int RemovedCount);

/// <summary>
/// 本地文件夹任务的创建 / 扫描同步。文件管理铁律：
/// - 原始文件夹始终保持原样：不删除、不移动、不重命名、不清空任何原始视频；
/// - 粗剪阶段点「保留 / 放弃」只记录决定（result_type），不碰任何文件夹；真正的输出统一在任务列表点「确认处理」时导出到用户选择的输出文件夹；
/// - 重扫时按「原路径 + 文件信息（大小 / 修改时间）」匹配历史任务记录，匹配成功则保留原处理决定与导出状态，文件信息变化则视为新文件重置；
/// - 扫描只是合并/补全记录，不因为文件暂时不在扫描结果中而删除历史记录；扫描本身不创建任何文件夹。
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

    /// <summary>按输入文件夹找到已有任务（含已完成 / 已放弃的历史任务）并更新其递归选项；没有则新建等待处理任务。
    /// 已有任务保留用户此前「确认处理」时选过的输出文件夹；新任务的输出文件夹只作为默认建议（同级「原名_处理后」），此时不会创建文件夹。</summary>
    public async Task<ProjectTask> EnsureTaskAsync(string inputDirectory, bool recursive, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(inputDirectory);
        if (input.Length == 0) throw new InvalidOperationException("请先选择输入文件夹。");
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        var defaultOutput = PathSafety.BuildProcessedDirectory(input);
        var validation = PathSafety.ValidateInputOutput(input, defaultOutput);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);

        var now = DateTimeOffset.Now;
        var tasks = await _repo.GetTasksAsync(ct);
        var existing = tasks.FirstOrDefault(t =>
            t.TaskType == ProjectTaskType.LocalFolder &&
            !string.IsNullOrWhiteSpace(t.Source) &&
            PathSafety.AreSameDirectory(t.Source, input));
        if (existing is not null)
        {
            if (string.IsNullOrWhiteSpace(existing.OutputDirectory))
                existing.OutputDirectory = defaultOutput;
            existing.Recursive = recursive;
            existing.UpdatedAt = now;
            existing.LastAccessedAt = now;
            if (existing.Status == ProjectTaskStatus.Abandoned)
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
            OutputDirectory = defaultOutput,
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

    /// <summary>
    /// 扫描任务输入文件夹并与任务内视频合并：
    /// 按原视频路径 + 文件信息（大小 / 修改时间）匹配历史记录，保留状态、片段与编号；
    /// 文件信息变化视为新文件并重置处理结果；新增文件创建新记录；不删除任何原始文件或历史记录。
    /// </summary>
    public async Task<LocalTaskSyncResult> SyncTaskAsync(ProjectTask task, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(task.Source);
        var defaultOutput = PathSafety.BuildProcessedDirectory(input);
        var validation = PathSafety.ValidateInputOutput(input, defaultOutput);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        // 输出文件夹只作为「确认处理」时的默认建议/用户选择记录；扫描阶段绝不创建文件夹、不写入任何文件
        if (string.IsNullOrWhiteSpace(task.OutputDirectory))
            task.OutputDirectory = defaultOutput;

        var scanned = _scanner.Scan(input, task.Recursive);
        var existing = (await _repo.GetVideosByTaskAsync(task.Id, ct)).ToList();
        var existingByPath = new Dictionary<string, VideoItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in existing)
        {
            var key = PathSafety.NormalizeDirectory(v.FilePath);
            if (key.Length > 0) existingByPath[key] = v;
        }

        int added = 0;
        var resultVideos = new List<VideoItem>(scanned.Count);
        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < scanned.Count; i++)
        {
            var path = scanned[i];
            var normalized = PathSafety.NormalizeDirectory(path);
            var fileName = Path.GetFileName(path);
            var fi = new FileInfo(path);
            long size = fi.Exists ? fi.Length : 0;
            long mtime = fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0;

            existingByPath.TryGetValue(normalized, out var video);
            if (video is null)
            {
                // 历史任务记录可能属于旧版单项目或已放弃任务：按路径匹配后重新归属到当前任务，保留历史状态
                var byPath = await _repo.GetVideoByPathAsync(path, ct);
                if (byPath is not null && byPath.Source == VideoSource.Local)
                    video = byPath;
            }

            if (video is null)
            {
                var created = new VideoItem
                {
                    Id = Guid.NewGuid().ToString("N"),
                    FilePath = path,
                    FileName = fileName,
                    BaseName = Path.GetFileNameWithoutExtension(path),
                    Extension = Path.GetExtension(path).ToLowerInvariant(),
                    SortIndex = i,
                    FileSizeBytes = size,
                    SourceModifiedUtcTicks = mtime,
                    Status = VideoStatus.Pending,
                    ResultKind = VideoResultKind.None,
                    NextClipNumber = 1,
                    Source = VideoSource.Local,
                    TaskId = task.Id
                };
                await _repo.AddVideoAsync(created, ct);
                resultVideos.Add(created);
                usedIds.Add(created.Id);
                added++;
                continue;
            }

            if (!usedIds.Add(video.Id)) continue;

            bool sourceChanged = HasSourceIdentity(video) && !MatchesSourceIdentity(video, size, mtime);
            if (sourceChanged)
                await ResetVideoForChangedSourceAsync(video, ct);
            else if (video.ExportedResultKind != VideoResultKind.None)
                await ValidateExportedFilesAsync(video, ct);

            video.FilePath = path;
            video.FileName = fileName;
            video.BaseName = Path.GetFileNameWithoutExtension(path);
            video.Extension = Path.GetExtension(path).ToLowerInvariant();
            video.SortIndex = i;
            video.TaskId = task.Id;
            video.Source = VideoSource.Local;
            video.FileSizeBytes = size;
            video.SourceModifiedUtcTicks = mtime;
            video.UpdatedAt = DateTimeOffset.Now;
            await _repo.UpdateVideoAsync(video, ct);
            resultVideos.Add(video);
        }

        resultVideos = resultVideos.OrderBy(v => v.SortIndex).ToList();
        if (!string.IsNullOrEmpty(task.CurrentItemId) && resultVideos.All(v => v.Id != task.CurrentItemId))
            task.CurrentItemId = null;

        task = await ApplyComputedStateAsync(task, resultVideos, ct);
        return new LocalTaskSyncResult(task, resultVideos, added, 0);
    }

    private static bool HasSourceIdentity(VideoItem video) =>
        video.FileSizeBytes > 0 || video.SourceModifiedUtcTicks > 0;

    /// <summary>路径相同且文件大小一致；若历史记录保存了修改时间，则修改时间也必须一致。</summary>
    private static bool MatchesSourceIdentity(VideoItem video, long size, long mtime)
    {
        if (video.FileSizeBytes != size) return false;
        if (video.SourceModifiedUtcTicks > 0 && video.SourceModifiedUtcTicks != mtime) return false;
        return true;
    }

    private async Task ResetVideoForChangedSourceAsync(VideoItem video, CancellationToken ct)
    {
        var clips = await _repo.GetClipsAsync(video.Id, ct);
        foreach (var clip in clips)
        {
            await _repo.DeleteClipAsync(clip.Id, ct);
            if (!string.IsNullOrEmpty(clip.ThumbnailPath))
            {
                try { if (File.Exists(clip.ThumbnailPath)) File.Delete(clip.ThumbnailPath); } catch { /* 忽略 */ }
            }
        }
        video.Status = VideoStatus.Pending;
        video.ResultKind = VideoResultKind.None;
        video.ExportedResultKind = VideoResultKind.None;
        video.ExportedAt = null;
        video.OutputFilePath = null;
        video.CompletedAt = null;
        video.ErrorMessage = null;
        video.PlaybackPositionMs = 0;
        video.InPointMs = null;
        video.OutPointMs = null;
        video.NextClipNumber = 1;
    }

    /// <summary>
    /// 重扫时复核已导出结果文件是否仍在：输出文件夹里的完整视频 / 筛选片段缺失、或导出决定与当前决定不一致，
    /// 只清掉「已导出」标记（原片段处理决定保留不变），让任务回到「待确认处理」，可再次点「确认处理」重新导出。
    /// </summary>
    private async Task ValidateExportedFilesAsync(VideoItem video, CancellationToken ct)
    {
        bool fullMissing = video.ExportedResultKind == VideoResultKind.FullSaved &&
            (string.IsNullOrWhiteSpace(video.OutputFilePath) || !File.Exists(video.OutputFilePath));

        bool clipsMissing = false;
        var clips = await _repo.GetClipsAsync(video.Id, ct);
        foreach (var clip in clips)
        {
            if (clip.ExportStatus == ClipExportStatus.Exported &&
                (string.IsNullOrWhiteSpace(clip.ExportedPath) || !File.Exists(clip.ExportedPath)))
            {
                clip.ExportStatus = ClipExportStatus.NotExported;
                clip.ExportError = null;
                clip.ExportedPath = null;
                clip.ExportedAt = null;
                clip.TempPath = null;
                clip.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateClipAsync(clip, null, ct);
                clipsMissing = true;
            }
            else if (clip.ExportStatus != ClipExportStatus.Exported)
            {
                clipsMissing = true;
            }
        }
        bool decisionChanged = video.ExportedResultKind != video.ResultKind;
        if (!fullMissing && !clipsMissing && !decisionChanged) return;

        video.ExportedResultKind = VideoResultKind.None;
        video.ExportedAt = null;
        video.OutputFilePath = null;
        video.ErrorMessage = "输出文件夹里的文件已不存在或与当前选择不一致，可点「确认处理」重新导出";
    }

    /// <summary>
    /// 放弃整个本地任务：只清理任务队列内未导出片段记录；保留已导出片段记录与磁盘文件，
    /// 不移动/删除/重命名任何原始视频，也不把视频误标为已完成；任务标记为「已放弃」。
    /// 返回 (保留的已导出片段数, 移除的视频记录数)。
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
            if (exported.Count == 0 && video.ExportedResultKind != VideoResultKind.FullSaved)
            {
                await _repo.DeleteVideosAsync(new[] { video.Id }, ct);
                removedVideos++;
            }
            else
            {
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

    /// <summary>
    /// 根据任务内视频状态计算进度与状态（两阶段）：
    /// - 已粗剪（点过保留 / 放弃）= IsTrimFinished；已导出（点「确认处理」导出成功）= IsCompleted；
    /// - 全部视频都已粗剪且全部已导出 → 已完成；
    /// - 全部视频都已粗剪但还有没导出的 → 待确认处理（除非上次导出刚失败 → 导出失败）；
    /// - 还有视频没粗剪 → 回到待继续（暂停）。
    /// </summary>
    private async Task<ProjectTask> ApplyComputedStateAsync(ProjectTask task, IReadOnlyList<VideoItem> videos, CancellationToken ct)
    {
        int total = videos.Count;
        int decided = videos.Count(v => v.IsTrimFinished);
        int done = videos.Count(v => v.IsCompleted);
        task.Progress = total > 0 ? Math.Round(done * 100.0 / total, 1) : 0;

        if (task.Status == ProjectTaskStatus.Abandoned)
        {
            // 已放弃的任务不自动改回其他状态
        }
        else if (total == 0)
        {
            if (task.Status is not (ProjectTaskStatus.Waiting or ProjectTaskStatus.Abandoned))
                task.Status = ProjectTaskStatus.Waiting;
        }
        else if (done == total)
        {
            task.Status = ProjectTaskStatus.Completed;
            task.LastError = null;
        }
        else if (decided == total)
        {
            if (task.Status != ProjectTaskStatus.ExportFailed)
                task.Status = ProjectTaskStatus.WaitingExport;
        }
        else
        {
            // 还有视频没选保留 / 放弃：之前已完成 / 待确认 / 导出失败都回到待继续
            if (task.Status is ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed or ProjectTaskStatus.WaitingExport)
                task.Status = ProjectTaskStatus.Paused;
        }

        task.UpdatedAt = DateTimeOffset.Now;
        await _repo.UpsertTaskAsync(task, ct);
        return task;
    }
}
