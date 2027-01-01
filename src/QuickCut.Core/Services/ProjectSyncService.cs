using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public sealed record ProjectSyncResult(ProjectState Project, IReadOnlyList<VideoItem> Videos, int AddedCount, int RemovedCount);

/// <summary>
/// 旧版单一本地项目的扫描同步（仅用于兼容 v1.1 及更早数据）：
/// 同样遵守原文件夹只读原则——不删除、不移动、不重命名原始视频，输出固定到同级「原名_处理后」；
/// 重扫按路径 + 文件信息匹配历史记录并保留 trimmed / full_saved 状态。
/// </summary>
public sealed class ProjectSyncService
{
    private readonly IQuickCutRepository _repo;
    private readonly VideoScanner _scanner;

    public ProjectSyncService(IQuickCutRepository repo, VideoScanner scanner)
    {
        _repo = repo;
        _scanner = scanner;
    }

    public async Task<ProjectSyncResult> SyncAsync(string inputDirectory, bool recursive, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(inputDirectory);
        var output = PathSafety.BuildProcessedDirectory(input);

        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        // 扫描阶段不创建任何输出文件夹；真正导出发生在任务「确认处理」
        var scanned = _scanner.Scan(input, recursive);
        var project = await _repo.GetProjectAsync(ct);
        // 旧版本地记录（task_id 为空）；多任务列表里的任务视频不受影响
        var existing = (await _repo.GetVideosAsync(VideoSource.Local, ct)).ToList();

        if (!PathSafety.AreSameDirectory(project.InputDirectory, input) || !PathSafety.AreSameDirectory(project.OutputDirectory, output))
        {
            await _repo.UpdateProjectFoldersAsync(input, output, ct);
            project.InputDirectory = input;
            project.OutputDirectory = output;
        }

        var keptById = new Dictionary<string, VideoItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in existing)
        {
            var key = PathSafety.NormalizeDirectory(v.FilePath);
            if (key.Length > 0 && !keptById.ContainsKey(key)) keptById[key] = v;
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

            keptById.TryGetValue(normalized, out var video);
            if (video is null)
            {
                var byPath = await _repo.GetVideoByPathAsync(path, ct);
                if (byPath is not null && byPath.Source == VideoSource.Local && string.IsNullOrEmpty(byPath.TaskId))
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
                    NextClipNumber = 1
                };
                await _repo.AddVideoAsync(created, ct);
                resultVideos.Add(created);
                usedIds.Add(created.Id);
                added++;
                continue;
            }

            if (!usedIds.Add(video.Id)) continue;

            bool hasIdentity = video.FileSizeBytes > 0 || video.SourceModifiedUtcTicks > 0;
            bool matches = video.FileSizeBytes == size && (video.SourceModifiedUtcTicks <= 0 || video.SourceModifiedUtcTicks == mtime);
            if (hasIdentity && !matches)
            {
                var oldClips = await _repo.GetClipsAsync(video.Id, ct);
                foreach (var old in oldClips)
                {
                    await _repo.DeleteClipAsync(old.Id, ct);
                    if (!string.IsNullOrEmpty(old.ThumbnailPath))
                    {
                        try { if (File.Exists(old.ThumbnailPath)) File.Delete(old.ThumbnailPath); } catch { /* 忽略 */ }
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

            video.FilePath = path;
            video.FileName = fileName;
            video.BaseName = Path.GetFileNameWithoutExtension(path);
            video.Extension = Path.GetExtension(path).ToLowerInvariant();
            video.SortIndex = i;
            video.FileSizeBytes = size;
            video.SourceModifiedUtcTicks = mtime;
            video.UpdatedAt = DateTimeOffset.Now;
            await _repo.UpdateVideoAsync(video, ct);
            resultVideos.Add(video);
        }

        resultVideos = resultVideos.OrderBy(v => v.SortIndex).ToList();
        if (!string.IsNullOrEmpty(project.CurrentVideoId) && resultVideos.All(v => v.Id != project.CurrentVideoId))
        {
            await _repo.SetCurrentVideoAsync(null, ct);
            project.CurrentVideoId = null;
        }

        return new ProjectSyncResult(project, resultVideos, added, 0);
    }
}
