using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public sealed record LocalTaskSyncResult(ProjectTask Task, IReadOnlyList<VideoItem> Videos, int AddedCount, int RemovedCount);

/// <summary>
/// 本地文件夹任务的创建 / 扫描同步。文件管理铁律：
/// - 原始文件夹始终保持原样：不删除、不移动、不重命名、不清空任何原始视频；
/// - 唯一输出位置是输入文件夹同级的「原文件夹名称_处理后」；
/// - 重扫时按「原路径 + 文件信息（大小 / 修改时间）」匹配历史任务记录，匹配成功则保留并显示原处理状态
///   （trimmed / full_saved），文件信息变化则视为新文件重置状态；
/// - 扫描只是合并/补全记录，不因为文件暂时不在扫描结果中而删除历史记录。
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

    /// <summary>按输入文件夹找到已有任务（含已完成 / 已放弃的历史任务）并更新其派生输出目录 / 递归选项；没有则新建等待处理任务。</summary>
    public async Task<ProjectTask> EnsureTaskAsync(string inputDirectory, bool recursive, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(inputDirectory);
        if (input.Length == 0) throw new InvalidOperationException("请先选择输入文件夹。");
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        var output = PathSafety.BuildProcessedDirectory(input);
        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);

        var now = DateTimeOffset.Now;
        var tasks = await _repo.GetTasksAsync(ct);
        var existing = tasks.FirstOrDefault(t =>
            t.TaskType == ProjectTaskType.LocalFolder &&
            !string.IsNullOrWhiteSpace(t.Source) &&
            PathSafety.AreSameDirectory(t.Source, input));
        if (existing is not null)
        {
            existing.OutputDirectory = output;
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

    /// <summary>
    /// 扫描任务输入文件夹并与任务内视频合并：
    /// 按原视频路径 + 文件信息（大小 / 修改时间）匹配历史记录，保留状态、片段与编号；
    /// 文件信息变化视为新文件并重置处理结果；新增文件创建新记录；不删除任何原始文件或历史记录。
    /// </summary>
    public async Task<LocalTaskSyncResult> SyncTaskAsync(ProjectTask task, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(task.Source);
        var output = PathSafety.BuildProcessedDirectory(input);
        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        task.OutputDirectory = output;
        Directory.CreateDirectory(output);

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
            else if (video.ResultKind == VideoResultKind.None &&
                     video.Status is VideoStatus.Completed or VideoStatus.CompletedWithErrors)
                await NormalizeLegacyCompletionAsync(video, ct);
            else if (video.IsCompleted)
                await ValidateCompletionFilesAsync(video, ct);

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
        video.OutputFilePath = null;
        video.CompletedAt = null;
        video.ErrorMessage = null;
        video.PlaybackPositionMs = 0;
        video.InPointMs = null;
        video.OutPointMs = null;
        video.NextClipNumber = 1;
    }

    /// <summary>旧版本把「跳过无片段视频」误标为已完成：没有实际导出结果时一律恢复为未完成。</summary>
    private async Task NormalizeLegacyCompletionAsync(VideoItem video, CancellationToken ct)
    {
        var clips = await _repo.GetClipsAsync(video.Id, ct);
        bool allClipsExported = clips.Count > 0 && clips.All(c =>
            c.ExportStatus == ClipExportStatus.Exported &&
            !string.IsNullOrWhiteSpace(c.ExportedPath) &&
            File.Exists(c.ExportedPath));
        if (allClipsExported)
        {
            video.ResultKind = VideoResultKind.Trimmed;
            video.Status = VideoStatus.Completed;
            video.OutputFilePath = clips.OrderBy(c => c.Number).First().ExportedPath;
            video.CompletedAt ??= video.UpdatedAt;
        }
        else
        {
            video.Status = VideoStatus.Pending;
            video.ResultKind = VideoResultKind.None;
            video.OutputFilePath = null;
            video.CompletedAt = null;
        }
    }

    /// <summary>重扫时复核已标记完成的结果文件是否仍存在；缺失则回到未完成/处理中，缺失的片段可重新导出。</summary>
    private async Task ValidateCompletionFilesAsync(VideoItem video, CancellationToken ct)
    {
        bool fullMissing = video.ResultKind == VideoResultKind.FullSaved &&
            (string.IsNullOrWhiteSpace(video.OutputFilePath) || !File.Exists(video.OutputFilePath));

        bool clipsMissing = false;
        var clips = await _repo.GetClipsAsync(video.Id, ct);
        // 放弃原片段（trimmed）允许没有任何筛选片段：此时新文件夹没有输出，视频依然算粗剪完成
        if (video.ResultKind == VideoResultKind.Trimmed || (video.ResultKind == VideoResultKind.FullSaved && clips.Count > 0))
        {
            foreach (var clip in clips)
            {
                if (clip.ExportStatus == ClipExportStatus.Exported &&
                    (string.IsNullOrWhiteSpace(clip.ExportedPath) || !File.Exists(clip.ExportedPath)))
                {
                    clip.ExportStatus = ClipExportStatus.Failed;
                    clip.ExportError = "导出文件已不存在，需要重新导出";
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
        }
        if (!fullMissing && !clipsMissing) return;

        video.Status = VideoStatus.InProgress;
        video.ResultKind = VideoResultKind.None;
        video.OutputFilePath = null;
        video.CompletedAt = null;
        video.ErrorMessage = fullMissing
            ? "保留的原视频输出文件已不存在，需要重新导出"
            : "部分筛选片段输出文件已不存在，需要重新导出";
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
            if (exported.Count == 0 && video.ResultKind != VideoResultKind.FullSaved)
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
    /// 根据任务内视频状态计算进度与状态：只有「已完成 + 有明确结果（trimmed / full_saved）」才计入完成；
    /// 导出失败 / 取消保持未完成（不会因为点击过完成就标记成功）。不改变运行中的状态，除非全部真正完成。
    /// </summary>
    private async Task<ProjectTask> ApplyComputedStateAsync(ProjectTask task, IReadOnlyList<VideoItem> videos, CancellationToken ct)
    {
        int total = videos.Count;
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
        }
        else if (task.Status is ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed)
        {
            // 之前已完成，但重扫后加入了新视频 / 有未完成记录：回到待继续
            task.Status = ProjectTaskStatus.Paused;
        }

        task.UpdatedAt = DateTimeOffset.Now;
        await _repo.UpsertTaskAsync(task, ct);
        return task;
    }
}
