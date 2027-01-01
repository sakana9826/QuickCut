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
    private readonly Dictionary<string, Task<string?>> _inflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _inflightLock = new();

    public FfmpegWaveformService(IFfmpegTools tools, AppPaths paths, ILogger logger)
    {
        _tools = tools;
        _paths = paths;
        _logger = logger;
    }

    public Task<string?> GenerateWaveformAsync(string mediaPath, CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(mediaPath) || !File.Exists(mediaPath)) return Task.FromResult<string?>(null);
            var fi = new FileInfo(mediaPath);
            var dir = Path.Combine(_paths.ThumbnailDirectory, "waveforms");
            Directory.CreateDirectory(dir);
            var key = $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|v2";
            var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..20];
            var output = Path.Combine(dir, "wave_" + hash + ".png");
            if (File.Exists(output) && new FileInfo(output).Length > 0) return Task.FromResult<string?>(output);

            // 同一张波形可能同时被「预加载」和「切换到该视频」请求：共用同一个生成任务，避免两个 FFmpeg 写同一个临时文件
            lock (_inflightLock)
            {
                if (_inflight.TryGetValue(output, out var running)) return running;
                var task = Task.Run(() => GenerateCoreAsync(mediaPath, output, ct));
                _inflight[output] = task;
                _ = task.ContinueWith(_ =>
                {
                    lock (_inflightLock) _inflight.Remove(output);
                }, TaskScheduler.Default);
                return task;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "生成音频波形异常 {File}", mediaPath);
            return Task.FromResult<string?>(null);
        }
    }

    private async Task<string?> GenerateCoreAsync(string mediaPath, string output, CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (File.Exists(output) && new FileInfo(output).Length > 0) return output;
                var ffmpeg = _tools.FfmpegPath;
                // 临时文件名唯一：避免并发时互相覆盖 / 误删
                var temp = output + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.png";
                var args = new[]
                {
                    "-hide_banner", "-loglevel", "error", "-nostats", "-y",
                    "-i", mediaPath,
                    "-filter_complex", "aformat=channel_layouts=mono,showwavespic=s=1400x180:colors=0x8B5CF6:scale=sqrt",
                    "-frames:v", "1",
                    temp
                };
                var result = await ProcessRunner.RunAsync(ffmpeg, args, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
                if (result.Cancelled || ct.IsCancellationRequested)
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
                    return null;
                }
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
