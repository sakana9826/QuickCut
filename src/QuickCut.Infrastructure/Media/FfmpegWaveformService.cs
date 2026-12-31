using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using QuickCut.Core.Abstractions;
using QuickCut.Infrastructure.Processes;
using Serilog;

namespace QuickCut.Infrastructure.Media;

/// <summary>
/// 用 FFmpeg 的 showwavespic 滤镜直接生成音频波形 PNG 并缓存到缩略图目录的 waveforms 子目录。
/// 只解码音频流、一次成图，不把整首音频读入内存；同一文件（路径 + 大小 + 修改时间）只生成一次。
/// </summary>
public sealed class FfmpegWaveformService : IWaveformService
{
    private readonly IFfmpegTools _tools;
    private readonly AppPaths _paths;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(2, 2);

    public FfmpegWaveformService(IFfmpegTools tools, AppPaths paths, ILogger logger)
    {
        _tools = tools;
        _paths = paths;
        _logger = logger;
    }

    public async Task<string?> GenerateWaveformAsync(string mediaPath, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return null;
            var fi = new FileInfo(mediaPath);
            var dir = Path.Combine(_paths.ThumbnailDirectory, "waveforms");
            Directory.CreateDirectory(dir);
            var key = $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|v2";
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..20];
            var output = Path.Combine(dir, "wave_" + hash + ".png");
            if (File.Exists(output) && new FileInfo(output).Length > 0) return output;

            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(output) && new FileInfo(output).Length > 0) return output;
                var ffmpeg = _tools.FfmpegPath;
                var temp = output + ".tmp.png";
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
                var args = new[]
                {
                    "-hide_banner", "-loglevel", "error", "-nostats", "-y",
                    "-i", mediaPath,
                    "-filter_complex", "aformat=channel_layouts=mono,showwavespic=s=1400x180:colors=0x8B5CF6:scale=sqrt",
                    "-frames:v", "1",
                    temp
                };
                var result = await ProcessRunner.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                if (result.Cancelled || ct.IsCancellationRequested) return null;
                if (result.ExitCode != 0 || result.TimedOut || !File.Exists(temp) || new FileInfo(temp).Length <= 0)
                {
                    _logger.Warning("生成音频波形失败 {File}: {Error}", mediaPath, result.StdErr);
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
                    return null;
                }
                File.Move(temp, output, overwrite: true);
                return output;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "生成音频波形异常 {File}", mediaPath);
            return null;
        }
    }
}
