using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public sealed record ProjectSyncResult(ProjectState Project, IReadOnlyList<VideoItem> Videos, int AddedCount, int RemovedCount);

/// <summary>扫描输入目录并与数据库中的项目合并，保留已完成视频的状态、片段与编号。</summary>
public sealed class ProjectSyncService
{
    private readonly IQuickCutRepository _repo;
    private readonly VideoScanner _scanner;

    public ProjectSyncService(IQuickCutRepository repo, VideoScanner scanner)
    {
        _repo = repo;
        _scanner = scanner;
    }

    public async Task<ProjectSyncResult> SyncAsync(string inputDirectory, string outputDirectory, bool recursive, CancellationToken ct = default)
    {
        var input = PathSafety.NormalizeDirectory(inputDirectory);
        var output = PathSafety.NormalizeDirectory(outputDirectory);

        var validation = PathSafety.ValidateInputOutput(input, output);
        if (!validation.IsValid) throw new InvalidOperationException(validation.Message);
        if (!Directory.Exists(input)) throw new DirectoryNotFoundException($"输入文件夹不存在：{input}");

        Directory.CreateDirectory(output);

        var scanned = _scanner.Scan(input, recursive);
        var project = await _repo.GetProjectAsync(ct);
        // 本地项目只管理本地文件夹来源的视频；在线下载的视频记录不受同步 / 清理影响
        var existing = (await _repo.GetVideosAsync(VideoSource.Local, ct)).ToList();

        bool inputChanged = existing.Count > 0 && !PathSafety.AreSameDirectory(project.InputDirectory, input);
        if (inputChanged)
        {
            await _repo.ResetProjectDataAsync(input, output, ct);
            project = await _repo.GetProjectAsync(ct);
            existing.Clear();
        }
        else if (!PathSafety.AreSameDirectory(project.InputDirectory, input) || !PathSafety.AreSameDirectory(project.OutputDirectory, output))
        {
            await _repo.UpdateProjectFoldersAsync(input, output, ct);
            project.InputDirectory = input;
            project.OutputDirectory = output;
        }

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
                    NextClipNumber = 1
                };
                await _repo.AddVideoAsync(created, ct);
                resultVideos.Add(created);
                added++;
            }
        }

        resultVideos = resultVideos.OrderBy(v => v.SortIndex).ToList();
        if (!string.IsNullOrEmpty(project.CurrentVideoId) && resultVideos.All(v => v.Id != project.CurrentVideoId))
        {
            await _repo.SetCurrentVideoAsync(null, ct);
            project.CurrentVideoId = null;
        }

        return new ProjectSyncResult(project, resultVideos, added, removedIds.Count);
    }
}
