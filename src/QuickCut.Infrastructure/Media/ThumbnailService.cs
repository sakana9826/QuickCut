using QuickCut.Core.Abstractions;
using QuickCut.Infrastructure.Processes;
using Serilog;

namespace QuickCut.Infrastructure.Media;

public sealed class ThumbnailService : IThumbnailService
{
    private readonly IFfmpegTools _tools;
    private readonly AppPaths _paths;
    private readonly ILogger _logger;

    public ThumbnailService(IFfmpegTools tools, AppPaths paths, ILogger logger)
    {
        _tools = tools;
        _paths = paths;
        _logger = logger;
    }

    public async Task<string?> GenerateThumbnailAsync(string videoPath, long timeMs, string clipId, CancellationToken ct = default)
    {
        try
        {
            Directory.CreateDirectory(_paths.ThumbnailDirectory);
            var safeId = string.Concat(clipId.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (safeId.Length == 0) safeId = Guid.NewGuid().ToString("N");
            var output = Path.Combine(_paths.ThumbnailDirectory, safeId + ".jpg");
            // 已生成过（例如任务封面按任务 ID 缓存）直接复用，避免每次刷新任务列表都重新抽帧
            if (File.Exists(output) && new FileInfo(output).Length > 0) return output;
            var seconds = Math.Max(0, timeMs) / 1000.0;
            var args = new[]
            {
                "-hide_banner", "-loglevel", "error", "-y",
                "-ss", seconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                "-i", videoPath,
                "-frames:v", "1",
                "-vf", "scale=320:-2:flags=lanczos",
                "-q:v", "4", "-an", "-sn",
                output
            };
            var result = await ProcessRunner.RunAsync(_tools.FfmpegPath, args, TimeSpan.FromSeconds(25), ct);
            if (result.ExitCode == 0 && File.Exists(output) && new FileInfo(output).Length > 0)
                return output;

            if (File.Exists(output)) { try { File.Delete(output); } catch { } }
            _logger.Warning("缩略图生成失败 {Video} @ {Ms}ms: {Error}", videoPath, timeMs, result.StdErr.Trim());
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "缩略图生成异常 {Video}", videoPath);
            return null;
        }
    }
}
