using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;

namespace QuickCut.Core.Services;

/// <summary>
/// 首页统一任务列表的数据投影：把「本地文件夹任务（tasks 表）」「旧版单一本地项目」「在线任务（download_tasks 表）」
/// 统一映射为 TaskBoardItem，供首页做统计、筛选、排序与继续处理。
/// 在线任务不复制一份数据到 tasks 表，避免双写不一致；下载/粗剪/导出状态直接来自既有持久化记录。
/// </summary>
public sealed class TaskBoardService
{
    private readonly IQuickCutRepository _repo;
    private readonly IOnlineTaskStore _online;

    public TaskBoardService(IQuickCutRepository repo, IOnlineTaskStore online)
    {
        _repo = repo;
        _online = online;
    }

    /// <summary>启动恢复：上次异常退出时滞留在「正在粗剪 / 正在导出 / 等待导出」的本地任务统一回落为「已暂停」。</summary>
    public async Task<int> RecoverStaleTasksAsync(CancellationToken ct = default)
    {
        int affected = 0;
        var tasks = await _repo.GetTasksAsync(ct);
        foreach (var t in tasks)
        {
            if (t.Status is ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting or ProjectTaskStatus.WaitingExport)
            {
                t.Status = ProjectTaskStatus.Paused;
                t.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpsertTaskAsync(t, ct);
                affected++;
            }
        }
        return affected;
    }

    public async Task<IReadOnlyList<TaskBoardItem>> GetBoardAsync(CancellationToken ct = default)
    {
        var items = new List<TaskBoardItem>();
        var allClips = await _repo.GetAllClipsAsync(ct);
        var clipsByVideo = allClips.GroupBy(c => c.VideoId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var tasks = await _repo.GetTasksAsync(ct);
        foreach (var task in tasks.Where(t => t.TaskType == ProjectTaskType.LocalFolder))
        {
            var videos = await _repo.GetVideosByTaskAsync(task.Id, ct);
            items.Add(BuildLocalItem(task, videos, clipsByVideo, legacy: false));
        }

        // 旧版单一本地项目：videos 中 task_id 为空且 source = local 的记录
        var legacyVideos = await _repo.GetVideosAsync(VideoSource.Local, ct);
        if (legacyVideos.Count > 0)
        {
            var project = await _repo.GetProjectAsync(ct);
            items.Add(BuildLegacyItem(project, legacyVideos, clipsByVideo));
        }

        // 在线任务（含已移出队列但保留缓存记录的已完成任务，用于展示历史）
        var onlineTasks = await _online.GetTasksAsync(includeRemoved: true, ct);
        foreach (var ot in onlineTasks)
        {
            if (!ot.InQueue) continue; // 已移出队列（放弃 / 删除）的在线任务不再出现在首页列表
            items.Add(await BuildOnlineItemAsync(ot, clipsByVideo, ct));
        }

        return items;
    }

    /// <summary>任务封面抽帧时间：优先取视频中段（不超过 1.5 秒），时长未知时取 1 秒。</summary>
    private static long CoverTimeFor(long durationMs) => durationMs > 400 ? Math.Min(1500, durationMs / 2) : 1000;

    private static TaskBoardItem BuildLocalItem(ProjectTask task, IReadOnlyList<VideoItem> videos, Dictionary<string, List<ClipItem>> clipsByVideo, bool legacy)
    {
        var clips = videos.SelectMany(v => clipsByVideo.TryGetValue(v.Id, out var list) ? list : new List<ClipItem>()).ToList();
        int total = videos.Count;
        int decided = videos.Count(v => v.IsTrimFinished);
        int done = videos.Count(v => v.IsCompleted);
        int trimmed = videos.Count(v => v.IsTrimFinished && v.ResultKind == VideoResultKind.Trimmed);
        int fullSaved = videos.Count(v => v.IsTrimFinished && v.ResultKind == VideoResultKind.FullSaved);
        int exported = clips.Count(c => c.ExportStatus == ClipExportStatus.Exported);
        int pending = clips.Count - exported;

        var status = task.Status;
        if (task.Status == ProjectTaskStatus.Abandoned)
        {
            status = ProjectTaskStatus.Abandoned;
        }
        else if (total == 0)
        {
            status = ProjectTaskStatus.Waiting;
        }
        else if (done == total)
        {
            status = ProjectTaskStatus.Completed;
        }
        else if (decided == total)
        {
            status = task.Status == ProjectTaskStatus.ExportFailed ? ProjectTaskStatus.ExportFailed : ProjectTaskStatus.WaitingExport;
        }
        else if (status is ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed or ProjectTaskStatus.WaitingExport)
        {
            status = ProjectTaskStatus.Paused;
        }

        var current = videos.FirstOrDefault(v => v.Id == task.CurrentItemId)
                      ?? videos.FirstOrDefault(v => v.Status == VideoStatus.InProgress)
                      ?? videos.FirstOrDefault(v => v.Status == VideoStatus.Pending);
        var coverVideo = current is { IsAudioOnly: false } ? current : videos.FirstOrDefault(v => !v.IsAudioOnly);

        // 导出失败 / 待确认处理时给出原因（取最近一次失败记录）
        var failedVideo = videos.FirstOrDefault(v => v.IsTrimFinished && !v.IsCompleted && !string.IsNullOrWhiteSpace(v.ErrorMessage));
        string? error = null;
        if (status == ProjectTaskStatus.ExportFailed)
            error = !string.IsNullOrWhiteSpace(task.LastError) ? task.LastError : (failedVideo?.ErrorMessage ?? "上次导出未全部成功，可点击「确认处理」重试（已导出的文件不会重复生成）");
        else if (status == ProjectTaskStatus.WaitingExport && done > 0 && failedVideo is not null)
            error = failedVideo.ErrorMessage;

        return new TaskBoardItem
        {
            Id = task.Id,
            IsOnline = false,
            IsLegacy = legacy,
            Title = string.IsNullOrWhiteSpace(task.Name) ? "本地视频任务" : task.Name,
            Subtitle = task.Source,
            MediaMode = task.MediaType,
            CoverSourcePath = coverVideo?.FilePath,
            CoverKey = "cover_" + task.Id,
            CoverTimeMs = CoverTimeFor(coverVideo?.DurationMs ?? 0),
            Status = status,
            ProgressPercent = total > 0 ? Math.Round(decided * 100.0 / total, 1) : 0,
            ProgressText = total > 0
                ? $"已粗剪 {decided} / {total} · 已导出 {done} / {total}" + (fullSaved > 0 || trimmed > 0 ? $"（保留 {fullSaved} · 放弃 {trimmed}）" : "")
                : "还没有视频",
            VideoTotal = total,
            VideoDone = done,
            DecidedCount = decided,
            ClipCount = clips.Count,
            ExportedCount = exported,
            PendingClipCount = pending,
            CurrentItemText = current is null ? "" : $"当前处理：{current.FileName}",
            ClipText = clips.Count == 0 ? "还没有片段" : $"片段 {clips.Count} 个 · 已导出 {exported} 个",
            ErrorMessage = error,
            OutputDirectory = done > 0 ? task.OutputDirectory : null,
            CanConfirmProcess = decided > 0,
            CreatedAt = task.CreatedAt,
            LastAccessedAt = task.LastAccessedAt,
            ActionText = status == ProjectTaskStatus.Completed ? "查看" : "继续处理",
            CanContinue = true,
            CanAbandon = !legacy
        };
    }

    private static TaskBoardItem BuildLegacyItem(ProjectState project, IReadOnlyList<VideoItem> videos, Dictionary<string, List<ClipItem>> clipsByVideo)
    {
        var clips = videos.SelectMany(v => clipsByVideo.TryGetValue(v.Id, out var list) ? list : new List<ClipItem>()).ToList();
        int total = videos.Count;
        int decided = videos.Count(v => v.IsTrimFinished);
        int done = videos.Count(v => v.IsCompleted);
        int exported = clips.Count(c => c.ExportStatus == ClipExportStatus.Exported);

        ProjectTaskStatus status;
        if (total > 0 && done == total) status = ProjectTaskStatus.Completed;
        else if (total > 0 && decided == total) status = ProjectTaskStatus.WaitingExport;
        else if (clips.Count > 0 || decided > 0 || videos.Any(v => v.Status == VideoStatus.InProgress)) status = ProjectTaskStatus.Paused;
        else status = ProjectTaskStatus.Waiting;

        var current = videos.FirstOrDefault(v => v.Id == project.CurrentVideoId)
                      ?? videos.FirstOrDefault(v => v.Status == VideoStatus.InProgress)
                      ?? videos.FirstOrDefault();
        var coverVideo = current is { IsAudioOnly: false } ? current : videos.FirstOrDefault(v => !v.IsAudioOnly);

        var folder = project.InputDirectory;
        var name = string.IsNullOrWhiteSpace(folder) ? "本地视频项目" : (Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } n ? n : folder);

        return new TaskBoardItem
        {
            Id = "legacy:local",
            IsOnline = false,
            IsLegacy = true,
            Title = name,
            Subtitle = folder,
            MediaMode = MediaMode.Video,
            CoverSourcePath = coverVideo?.FilePath,
            CoverKey = "cover_legacy_local",
            CoverTimeMs = CoverTimeFor(coverVideo?.DurationMs ?? 0),
            Status = status,
            ProgressPercent = total > 0 ? Math.Round(decided * 100.0 / total, 1) : 0,
            ProgressText = total > 0 ? $"已粗剪 {decided} / {total} · 已导出 {done} / {total}" : "还没有视频",
            VideoTotal = total,
            VideoDone = done,
            DecidedCount = decided,
            ClipCount = clips.Count,
            ExportedCount = exported,
            PendingClipCount = clips.Count - exported,
            CurrentItemText = current is null ? "" : $"当前处理：{current.FileName}",
            ClipText = clips.Count == 0 ? "还没有片段" : $"片段 {clips.Count} 个 · 已导出 {exported} 个",
            ErrorMessage = null,
            OutputDirectory = done > 0 ? project.OutputDirectory : null,
            CanConfirmProcess = decided > 0,
            CreatedAt = project.UpdatedAt,
            LastAccessedAt = project.UpdatedAt,
            ActionText = status == ProjectTaskStatus.Completed ? "查看" : "继续处理",
            CanContinue = true,
            CanAbandon = false
        };
    }

    private async Task<TaskBoardItem> BuildOnlineItemAsync(DownloadTask task, Dictionary<string, List<ClipItem>> clipsByVideo, CancellationToken ct)
    {
        VideoItem? video = null;
        if (!string.IsNullOrWhiteSpace(task.SourceVideoId))
            video = await _repo.GetVideoAsync(task.SourceVideoId!, ct);
        if (video is null && !string.IsNullOrWhiteSpace(task.FilePath))
            video = await _repo.GetVideoByPathAsync(task.FilePath!, ct);

        var clips = video is not null && clipsByVideo.TryGetValue(video.Id, out var list) ? list : new List<ClipItem>();
        int exported = clips.Count(c => c.ExportStatus == ClipExportStatus.Exported);

        ProjectTaskStatus status;
        string? cutText = null;
        string progressText;
        double progress;

        switch (task.Status)
        {
            case DownloadStatus.Downloading:
                status = ProjectTaskStatus.Downloading;
                progress = Math.Clamp(task.ProgressPercent, 0, 100);
                progressText = $"下载 {progress:0}% · {task.Phase}";
                break;
            case DownloadStatus.Failed:
                status = ProjectTaskStatus.DownloadFailed;
                progress = 0;
                progressText = "下载失败，可重试";
                break;
            case DownloadStatus.Cancelled:
                status = ProjectTaskStatus.Paused;
                progress = 0;
                progressText = "下载已取消，可继续";
                break;
            case DownloadStatus.Ready:
                status = ProjectTaskStatus.Waiting;
                progress = 0;
                progressText = "等待下载";
                break;
            default: // Completed
                if (video is null)
                {
                    status = task.InQueue ? ProjectTaskStatus.DownloadCompleted : ProjectTaskStatus.Abandoned;
                    progress = task.InQueue ? 100 : 0;
                    progressText = task.InQueue ? "下载完成，等待创建素材记录" : "已放弃";
                }
                else
                {
                    switch (video.Status)
                    {
                        case VideoStatus.Completed when video.IsCompleted:
                            status = ProjectTaskStatus.Completed;
                            cutText = (video.ResultKind == VideoResultKind.FullSaved ? "原视频已完整保留（full_saved）" : "仅保留筛选片段（trimmed）") + " · 已导出";
                            break;
                        case VideoStatus.Completed when video.IsTrimFinished:
                            status = task.InQueue ? ProjectTaskStatus.WaitingExport : ProjectTaskStatus.Abandoned;
                            cutText = "已粗剪（" + (video.ResultKind == VideoResultKind.FullSaved ? "保留原片段" : "放弃原片段") + "），待确认处理";
                            break;
                        case VideoStatus.CompletedWithErrors:
                            status = ProjectTaskStatus.ExportFailed;
                            cutText = "有片段未成功导出";
                            break;
                        case VideoStatus.InProgress:
                            status = task.InQueue ? ProjectTaskStatus.Paused : ProjectTaskStatus.Abandoned;
                            cutText = clips.Count > 0 ? "粗剪中，可继续" : "正在粗剪";
                            break;
                        default:
                            status = task.InQueue ? ProjectTaskStatus.DownloadCompleted : ProjectTaskStatus.Abandoned;
                            cutText = task.InQueue ? "下载完成，等待粗剪" : "已放弃";
                            break;
                    }
                    progress = status == ProjectTaskStatus.Completed ? 100
                        : (video.IsTrimFinished ? 60
                        : (clips.Count > 0 ? Math.Round(exported * 100.0 / clips.Count, 1) : 0));
                    progressText = video.IsTrimFinished
                        ? $"已粗剪 · 原片段{(video.ResultKind == VideoResultKind.FullSaved ? "保留" : "放弃")} · {(video.IsCompleted ? "已导出" : "待确认处理")}"
                        : (clips.Count == 0 ? "已下载，尚未创建片段" : $"片段 {clips.Count} 个 · 已导出 {exported} 个");
                }
                break;
        }

        return new TaskBoardItem
        {
            Id = task.Id,
            IsOnline = true,
            IsLegacy = false,
            OnlineTaskId = task.Id,
            Title = string.IsNullOrWhiteSpace(task.Title) ? task.Url : task.Title,
            Subtitle = string.IsNullOrWhiteSpace(task.Uploader)
                ? task.Platform.ToDisplayName()
                : $"{task.Platform.ToDisplayName()} · {task.Uploader}",
            MediaMode = task.MediaMode,
            Status = status,
            ProgressPercent = progress,
            ProgressText = progressText,
            VideoTotal = video is null ? 0 : 1,
            VideoDone = video is { IsCompleted: true } ? 1 : 0,
            DecidedCount = video is { IsTrimFinished: true } ? 1 : 0,
            ClipCount = clips.Count,
            ExportedCount = exported,
            PendingClipCount = clips.Count - exported,
            CoverPath = task.ThumbnailPath,
            Platform = task.Platform.ToKey(),
            Author = task.Uploader,
            DownloadStatusText = task.Status.ToDisplayText(),
            CutStatusText = cutText ?? video?.Status.ToDisplayText(),
            ClipText = clips.Count == 0 ? "还没有片段" : $"片段 {clips.Count} 个 · 已导出 {exported} 个",
            ErrorMessage = task.Status == DownloadStatus.Failed ? (task.ErrorMessage ?? "下载失败")
                : (video is { IsTrimFinished: true, IsCompleted: false } && !string.IsNullOrWhiteSpace(video.ErrorMessage) ? video.ErrorMessage : null),
            OutputDirectory = video is { IsCompleted: true } && !string.IsNullOrWhiteSpace(video.OutputFilePath)
                ? Path.GetDirectoryName(video.OutputFilePath) : null,
            CanConfirmProcess = video is { IsTrimFinished: true },
            CreatedAt = task.CreatedAt,
            LastAccessedAt = task.UpdatedAt,
            ActionText = status == ProjectTaskStatus.Completed ? "查看" : (status is ProjectTaskStatus.DownloadFailed or ProjectTaskStatus.Downloading ? "查看进度" : "继续处理"),
            CanContinue = task.InQueue || task.Status == DownloadStatus.Completed,
            CanAbandon = task.InQueue
        };
    }
}
