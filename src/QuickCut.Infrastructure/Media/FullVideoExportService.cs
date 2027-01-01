using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.Infrastructure.Media;

/// <summary>
/// 完整保留导出：把原视频原样复制到「_处理后」文件夹。
/// - 只读取原文件，绝不移动 / 重命名 / 删除原文件；
/// - 先写入同目录临时文件，校验大小与可解析后再原子改名为正式文件；
/// - 绝不覆盖已有文件，重名自动追加 _2、_3…；
/// - 失败或取消只清理本次临时文件，不产生半成品，由调用方保持未完成状态并可重试恢复。
/// </summary>
public sealed class FullVideoExportService : IFullVideoExportService
{
    private const int BufferSize = 1024 * 1024;
    private readonly IMediaAnalyzer _analyzer;
    private readonly ILogger _logger;

    public FullVideoExportService(IMediaAnalyzer analyzer, ILogger logger)
    {
        _analyzer = analyzer;
        _logger = logger;
    }

    public async Task<FullVideoExportResult> ExportFullAsync(
        VideoItem video,
        string outputDirectory,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var outputDir = PathSafety.NormalizeDirectory(outputDirectory);
        if (string.IsNullOrWhiteSpace(outputDir))
            return Failure("尚未设置输出文件夹。");
        if (string.IsNullOrWhiteSpace(video.FilePath) || !File.Exists(video.FilePath))
            return Failure("找不到原始视频文件：" + video.FilePath);
        if (PathSafety.AreSameDirectory(outputDir, Path.GetDirectoryName(video.FilePath) ?? ""))
            return Failure("输出文件夹不能与原始视频所在文件夹相同（原文件夹必须保持原样）。");

        string? tempPath = null;
        try
        {
            Directory.CreateDirectory(outputDir);
        }
        catch (Exception ex)
        {
            return Failure("无法创建输出文件夹：" + ex.Message);
        }

        var sourceInfo = new FileInfo(video.FilePath);
        long sourceSize = sourceInfo.Length;
        string sourceName = Path.GetFileName(video.FilePath);

        try
        {
            // 断点恢复：若上次已完整复制并落位（数据库未来得及更新），校验通过后直接复用，避免重复生成 _2。
            var existing = await TryAcceptExistingAsync(video, outputDir, sourceName, sourceSize, ct);
            if (existing is not null)
            {
                _logger.Information("完整保留复用已校验文件 {File}", existing);
                return new FullVideoExportResult
                {
                    Success = true,
                    FinalFileName = Path.GetFileName(existing),
                    OutputPath = existing,
                    OutputBytes = new FileInfo(existing).Length
                };
            }

            var finalName = ResolveAvailableName(outputDir, sourceName, out bool adjusted);
            var ext = Path.GetExtension(finalName);
            var stem = Path.GetFileNameWithoutExtension(finalName);
            tempPath = Path.Combine(outputDir, $"{stem}.quickcut-tmp-{Guid.NewGuid():N}{ext}");

            progress?.Report(new ExportProgress
            {
                ClipId = "full:" + video.Id,
                ClipNumber = 1,
                FileName = finalName,
                TotalCount = 1,
                CompletedCount = 0,
                ClipFraction = 0,
                OverallFraction = 0,
                Status = ClipExportStatus.Exporting,
                Message = $"正在完整保留 {finalName}"
            });

            long copied = 0;
            await using (var input = new FileStream(video.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    copied += read;
                    double fraction = sourceSize > 0 ? Math.Clamp((double)copied / sourceSize, 0, 0.99) : 0;
                    progress?.Report(new ExportProgress
                    {
                        ClipId = "full:" + video.Id,
                        ClipNumber = 1,
                        FileName = finalName,
                        TotalCount = 1,
                        CompletedCount = 0,
                        ClipFraction = fraction,
                        OverallFraction = fraction,
                        Status = ClipExportStatus.Exporting,
                        Message = $"正在完整保留 {finalName}"
                    });
                }
                await output.FlushAsync(ct);
            }

            ct.ThrowIfCancellationRequested();

            // 校验：大小与源文件完全一致，并可被 FFprobe 正常解析
            var tempInfo = new FileInfo(tempPath);
            if (!tempInfo.Exists || tempInfo.Length <= 0)
                return FailAndClean(tempPath, "完整保留校验失败：未生成有效的输出文件。");
            if (tempInfo.Length != sourceSize)
                return FailAndClean(tempPath, $"完整保留校验失败：文件大小不一致（源 {sourceSize} 字节，输出 {tempInfo.Length} 字节）。");
            try
            {
                var probed = await _analyzer.ProbeAsync(tempPath, ct);
                if (probed.DurationMs <= 0)
                    return FailAndClean(tempPath, "完整保留校验失败：输出文件无法解析出有效时长。");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return FailAndClean(tempPath, "完整保留校验失败：输出文件无法被 FFprobe 解析（" + ex.Message + "）。");
            }

            ct.ThrowIfCancellationRequested();

            // 原子改名：目标被占用则继续追加后缀，绝不覆盖
            for (int suffix = 0; suffix < 10000; suffix++)
            {
                if (suffix > 0)
                {
                    finalName = FileNameService.WithSuffix(finalName, suffix + 1);
                    adjusted = true;
                }
                var finalPath = Path.Combine(outputDir, finalName);
                if (File.Exists(finalPath) || Directory.Exists(finalPath)) continue;
                try
                {
                    File.Move(tempPath!, finalPath, overwrite: false);
                    tempPath = null;
                    progress?.Report(new ExportProgress
                    {
                        ClipId = "full:" + video.Id,
                        ClipNumber = 1,
                        FileName = finalName,
                        TotalCount = 1,
                        CompletedCount = 1,
                        ClipFraction = 1,
                        OverallFraction = 1,
                        Status = ClipExportStatus.Exported,
                        Message = $"已完整保留 {finalName}"
                    });
                    _logger.Information("完整保留成功 {Source} → {Target}（{Bytes} 字节）", video.FilePath, finalPath, sourceSize);
                    return new FullVideoExportResult
                    {
                        Success = true,
                        FinalFileName = finalName,
                        OutputPath = finalPath,
                        OutputBytes = sourceSize,
                        FileNameAdjusted = adjusted
                    };
                }
                catch (IOException) when (File.Exists(finalPath) || Directory.Exists(finalPath))
                {
                    // 并发产生同名文件：换下一个后缀
                }
                catch (IOException ex)
                {
                    return FailAndClean(tempPath, "无法写入最终文件：" + ex.Message);
                }
            }
            return FailAndClean(tempPath, "完整保留失败：无法生成不冲突的输出文件名。");
        }
        catch (OperationCanceledException)
        {
            CleanupTemp(tempPath);
            progress?.Report(new ExportProgress
            {
                ClipId = "full:" + video.Id,
                ClipNumber = 1,
                FileName = sourceName,
                TotalCount = 1,
                CompletedCount = 0,
                ClipFraction = 0,
                OverallFraction = 1,
                Status = ClipExportStatus.Cancelled,
                Message = "已取消完整保留"
            });
            return new FullVideoExportResult { Cancelled = true, Error = "已取消完整保留（原文件未受影响）。" };
        }
        catch (Exception ex)
        {
            CleanupTemp(tempPath);
            _logger.Error(ex, "完整保留失败 {File}", video.FilePath);
            return Failure("完整保留失败：" + ex.Message);
        }
    }

    private async Task<string?> TryAcceptExistingAsync(VideoItem video, string outputDir, string sourceName, long sourceSize, CancellationToken ct)
    {
        var candidate = Path.Combine(outputDir, sourceName);
        if (!File.Exists(candidate)) return null;
        try
        {
            var info = new FileInfo(candidate);
            if (info.Length != sourceSize) return null;
            var sourceProbe = await _analyzer.ProbeAsync(video.FilePath, ct);
            var targetProbe = await _analyzer.ProbeAsync(candidate, ct);
            long tolerance = Math.Max(500, (long)(sourceProbe.DurationMs * 0.01));
            if (Math.Abs(sourceProbe.DurationMs - targetProbe.DurationMs) > tolerance) return null;
            return candidate;
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static string ResolveAvailableName(string outputDir, string fileName, out bool adjusted)
    {
        adjusted = false;
        bool Taken(string name) => File.Exists(Path.Combine(outputDir, name)) || Directory.Exists(Path.Combine(outputDir, name));
        if (!Taken(fileName)) return fileName;
        for (int suffix = 2; suffix <= 9999; suffix++)
        {
            var candidate = FileNameService.WithSuffix(fileName, suffix);
            if (!Taken(candidate))
            {
                adjusted = true;
                return candidate;
            }
        }
        adjusted = true;
        return FileNameService.WithSuffix(fileName, 9999);
    }

    private FullVideoExportResult Failure(string error) => new() { Success = false, Error = error };

    private FullVideoExportResult FailAndClean(string? tempPathToDelete, string error)
    {
        CleanupTemp(tempPathToDelete);
        _logger.Warning("完整保留导出失败：{Error}", error);
        return new FullVideoExportResult { Success = false, Error = error };
    }

    private void CleanupTemp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) { _logger.Warning(ex, "清理完整保留临时文件失败 {Path}", path); }
    }
}
