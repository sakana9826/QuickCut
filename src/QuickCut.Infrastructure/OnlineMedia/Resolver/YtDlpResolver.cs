using System.Globalization;
using System.Text;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Infrastructure.OnlineMedia.Infrastructure;
using Serilog;

namespace QuickCut.Infrastructure.OnlineMedia.Resolver;

/// <summary>
/// 基于 yt-dlp 的统一解析器：元数据解析、清晰度枚举、下载与音视频合并（由 yt-dlp 调用 FFmpeg 完成）。
/// 不包含任何平台专有 API，平台适配与更新完全交给 yt-dlp。
/// </summary>
public sealed class YtDlpResolver : IOnlineMediaResolver
{
    private readonly IYtDlpTools _tools;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private OnlineToolOptions _options = new();

    private CancellationTokenSource? _activeDownloadCts;
    private DownloadStatusSnapshot _snapshot = new() { Phase = "空闲" };
    private string? _activeTaskId;

    public YtDlpResolver(IYtDlpTools tools, ILogger logger)
    {
        _tools = tools;
        _logger = logger;
    }

    public void Configure(OnlineToolOptions options)
    {
        _options = (options ?? new OnlineToolOptions()).Clone();
    }

    public OnlinePlatform DetectPlatform(string url) => OnlineUrlParser.DetectPlatform(url);

    // ---------------- 元数据 ----------------

    public async Task<OnlineMediaInfo> GetVideoInfoAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new OnlineMediaException(OnlineErrorKind.InvalidUrl, "视频链接不能为空。");

        var platform = DetectPlatform(url);
        var args = new List<string>
        {
            "--dump-single-json",
            "--skip-download",
            "--no-playlist",
            "--no-warnings",
            "--socket-timeout", "20",
            "--retries", "2"
        };
        args.AddRange(BuildNetworkArgs());
        args.AddRange(BuildCookieArgs());
        args.Add(url);

        var exe = EnsureToolPath();
        _logger.Debug("yt-dlp 解析：{Url}", url);
        var run = await YtDlpProcess.RunAsync(exe, args, captureStdOut: true, timeoutMs: 120_000, ct: ct).ConfigureAwait(false);
        if (run.Cancelled && ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        ThrowIfStartFailed(run);

        if (run.TimedOut)
            throw new OnlineMediaException(OnlineErrorKind.Network, "解析超时：平台响应过慢或网络不通，请稍后重试。", run.StdErr);

        if (run.ExitCode != 0)
            throw MapFailure(run, downloadPhase: false, platform);

        try
        {
            var info = YtDlpJsonParser.Parse(run.StdOut);
            if (info.Platform == OnlinePlatform.Unknown) info.Platform = platform;
            if (string.IsNullOrWhiteSpace(info.WebPageUrl)) info.WebPageUrl = url;
            _logger.Information("解析成功：{Platform} {Id} 《{Title}》 {Formats} 档清晰度", info.Platform, info.RemoteId, info.Title, info.Formats.Count);
            return info;
        }
        catch (OnlineMediaException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "解析 yt-dlp 输出失败");
            throw new OnlineMediaException(OnlineErrorKind.Unknown, OnlineErrorMapper.ParseFallback, ex.Message, ex);
        }
    }

    public async Task<IReadOnlyList<MediaFormat>> GetAvailableFormatsAsync(string url, CancellationToken ct = default)
    {
        var info = await GetVideoInfoAsync(url, ct).ConfigureAwait(false);
        return info.Formats;
    }

    // ---------------- 下载 ----------------

    public async Task<DownloadResult> DownloadAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Url))
            throw new OnlineMediaException(OnlineErrorKind.InvalidUrl, "视频链接不能为空。");
        if (string.IsNullOrWhiteSpace(request.OutputDirectory))
            throw new InvalidOperationException("下载目录不能为空。");

        CancellationTokenSource linked;
        lock (_gate)
        {
            if (_activeDownloadCts is not null)
                throw new InvalidOperationException("已有下载任务正在进行（同一时间只允许一个下载）。");
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeDownloadCts = linked;
            _activeTaskId = request.TaskId;
            _snapshot = new DownloadStatusSnapshot { TaskId = request.TaskId, IsDownloading = true, Phase = "正在下载", Percent = 0 };
        }

        var platform = DetectPlatform(request.Url);
        var outputDir = Path.GetFullPath(request.OutputDirectory);
        Directory.CreateDirectory(outputDir);

        bool audioMode = request.MediaMode == MediaMode.Audio;
        string selector = audioMode
            ? "bestaudio/best"
            : (string.IsNullOrWhiteSpace(request.FormatSelector) ? "best" : request.FormatSelector);
        var args = new List<string>
        {
            "--newline",
            "--no-warnings",
            "--no-playlist",
            "--continue",
            "--no-mtime",
            "-f", selector,
            "-P", outputDir,
            "-o", "video.%(ext)s",
            "--progress-template",
            "download:__QC__|%(progress.status)s|%(progress.downloaded_bytes)s|%(progress.total_bytes)s|%(progress.total_bytes_estimate)s|%(progress.speed)s|%(progress.eta)s",
            "--socket-timeout", "20",
            "--retries", "3",
            "--fragment-retries", "5"
        };
        if (audioMode)
        {
            // 仅音频模式：默认直接保留 yt-dlp 选出的最佳音频流（不重新编码）；选择 MP3 / M4A / WAV 时交给 FFmpeg 转换
            var audioFormat = AudioFormats.Normalize(request.AudioFormat);
            if (audioFormat != AudioFormats.Original)
            {
                args.Add("--extract-audio");
                args.Add("--audio-format");
                args.Add(audioFormat);
                args.Add("--audio-quality");
                args.Add("0");
            }
        }
        var ffDir = (_options.FfmpegDirectory ?? "").Trim();
        if (ffDir.Length > 0 && Directory.Exists(ffDir))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffDir);
        }
        args.AddRange(BuildNetworkArgs());
        args.AddRange(BuildCookieArgs());
        args.Add(request.Url);

        var phase = "正在下载";
        var log = _logger;
        void Report(long? downloaded, long? total, double? speed, double? eta)
        {
            double percent = 0;
            if (total is > 0 && downloaded is not null)
                percent = Math.Clamp(downloaded.Value * 100.0 / total.Value, 0, 100);
            lock (_gate)
            {
                if (_activeTaskId != request.TaskId) return;
                _snapshot = new DownloadStatusSnapshot
                {
                    TaskId = request.TaskId, IsDownloading = true, Phase = phase,
                    DownloadedBytes = downloaded, TotalBytes = total, SpeedBps = speed, EtaSeconds = eta, Percent = percent
                };
            }
            try
            {
                progress?.Report(new DownloadProgress
                {
                    TaskId = request.TaskId, Phase = phase, DownloadedBytes = downloaded, TotalBytes = total,
                    SpeedBps = speed, EtaSeconds = eta, Percent = percent
                });
            }
            catch { /* 进度回调异常不影响下载 */ }
        }

        void OnStdOut(string line)
        {
            if (line.StartsWith("__QC__|", StringComparison.Ordinal))
            {
                var parts = line.Split('|');
                // __QC__ | status | downloaded | total | total_est | speed | eta
                if (parts.Length >= 7)
                {
                    var status = parts[1].Trim();
                    long? downloaded = ParseLong(parts[2]);
                    long? total = ParseLong(parts[3]) ?? ParseLong(parts[4]);
                    double? speed = ParseDouble(parts[5]);
                    double? eta = ParseDouble(parts[6]);
                    if (status is "downloading" or "finished") Report(downloaded, total, speed, eta);
                }
                return;
            }
            if (line.Contains("[ExtractAudio]", StringComparison.Ordinal))
            {
                if (phase != "正在转换音频…")
                {
                    phase = "正在转换音频…";
                    log.Information("yt-dlp 开始转换音频：任务 {Task}", request.TaskId);
                    DownloadStatusSnapshot snap;
                    lock (_gate) snap = _snapshot;
                    Report(snap.DownloadedBytes, snap.TotalBytes, null, null);
                }
                return;
            }
            if (line.Contains("[Merger]", StringComparison.Ordinal) ||
                line.Contains("[VideoRemuxer]", StringComparison.Ordinal) ||
                line.Contains("[Muxer]", StringComparison.Ordinal) ||
                line.Contains("[Fixup", StringComparison.Ordinal))
            {
                if (phase != "正在合并音视频…")
                {
                    phase = "正在合并音视频…";
                    log.Information("yt-dlp 开始合并音视频：任务 {Task}", request.TaskId);
                    DownloadStatusSnapshot snap;
                    lock (_gate) snap = _snapshot;
                    Report(snap.DownloadedBytes, snap.TotalBytes, null, null);
                }
                return;
            }
            if (line.StartsWith("[download] Destination:", StringComparison.Ordinal))
                log.Debug("yt-dlp 输出文件：{Line}", line);
        }

        void OnStdErr(string line)
        {
            if (line.Length > 0) log.Debug("yt-dlp stderr: {Line}", line);
        }

        var exe = EnsureToolPath();
        _logger.Information("开始下载：任务 {Task} · 平台 {Platform} · 格式 {Format}", request.TaskId, platform, request.FormatSelector);

        YtDlpRunResult run;
        try
        {
            run = await YtDlpProcess.RunAsync(exe, args, OnStdOut, OnStdErr, captureStdOut: false, timeoutMs: 0, ct: linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeDownloadCts, linked))
                {
                    _activeDownloadCts = null;
                    _activeTaskId = null;
                }
            }
        }

        try
        {
            if (run.Cancelled || linked.IsCancellationRequested)
            {
                lock (_gate) _snapshot = new DownloadStatusSnapshot { TaskId = request.TaskId, IsDownloading = false, Phase = "已取消", Percent = _snapshot.Percent };
                throw new OperationCanceledException("下载已取消", linked.Token);
            }
            ThrowIfStartFailed(run);
            if (run.ExitCode != 0)
                throw MapFailure(run, downloadPhase: true, platform);

            var file = FindDownloadedFile(outputDir);
            if (file is null)
            {
                throw new OnlineMediaException(
                    OnlineErrorKind.MergeFailed,
                    "下载完成但未找到输出文件（音视频合并可能失败）。请检查 FFmpeg 是否可用后重试。",
                    "no media file found in " + outputDir);
            }

            var size = new FileInfo(file).Length;
            lock (_gate) _snapshot = new DownloadStatusSnapshot { TaskId = request.TaskId, IsDownloading = false, Phase = "下载完成", Percent = 100 };
            _logger.Information("下载完成：任务 {Task} → {File}（{Size} MB）", request.TaskId, file, Math.Round(size / 1048576.0, 2));
            return new DownloadResult { FilePath = file, SizeBytes = size };
        }
        finally
        {
            linked.Dispose();
        }
    }

    public void CancelDownload()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _activeDownloadCts;
        try { cts?.Cancel(); } catch { /* 已释放 */ }
    }

    public DownloadStatusSnapshot GetDownloadStatus()
    {
        lock (_gate) return _snapshot;
    }

    // ---------------- 辅助 ----------------

    private string EnsureToolPath()
    {
        var exe = _tools.YtDlpPath;
        if (IsPathLike(exe) && !File.Exists(exe))
            throw MissingTool(exe);
        return exe;
    }

    private static bool IsPathLike(string path) =>
        Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar);

    private static OnlineMediaException MissingTool(string exe) => new(
        OnlineErrorKind.ToolMissing,
        "未找到 yt-dlp 解析引擎。请在「在线视频」页点击「更新 yt-dlp」下载，或在「设置 → 在线视频」中指定 yt-dlp.exe 路径。",
        "yt-dlp not found: " + exe);

    private void ThrowIfStartFailed(YtDlpRunResult run)
    {
        if (!run.StartFailed) return;
        _logger.Warning("启动 yt-dlp 失败：{Detail}", run.StdErr);
        throw MissingTool(_tools.YtDlpPath);
    }

    private OnlineMediaException MapFailure(YtDlpRunResult run, bool downloadPhase, OnlinePlatform platform)
    {
        var raw = run.StdErr;
        if (raw.Length == 0) raw = run.LastErrorLine;
        var (message, kind) = OnlineErrorMapper.Map(raw, downloadPhase, platform);
        _logger.Warning("yt-dlp 失败（{Phase} · {Kind}）：{Summary}", downloadPhase ? "下载" : "解析", kind, OnlineErrorMapper.ExtractSummary(raw));
        var detail = new StringBuilder();
        detail.Append(OnlineErrorMapper.ExtractSummary(raw));
        if (run.StdErr.Length > 0) detail.Append("\n--- stderr ---\n").Append(run.StdErr);
        if (run.StdOut.Length > 0) detail.Append("\n--- stdout ---\n").Append(run.StdOut);
        return new OnlineMediaException(kind, message, detail.ToString());
    }

    private List<string> BuildNetworkArgs()
    {
        var args = new List<string>();
        var proxy = (_options.ProxyUrl ?? "").Trim();
        if (proxy.Length > 0)
        {
            args.Add("--proxy");
            args.Add(proxy);
        }
        return args;
    }

    private List<string> BuildCookieArgs()
    {
        var args = new List<string>();
        var browser = CookieBrowsers.ResolveYtDlpSpec(_options.CookieBrowser);
        if (browser.Length > 0)
        {
            args.Add("--cookies-from-browser");
            args.Add(browser);
        }
        var file = (_options.CookieFile ?? "").Trim().Trim('"');
        if (file.Length > 0)
        {
            if (!File.Exists(file))
                throw new OnlineMediaException(OnlineErrorKind.CookiesRequired, "设置中配置的 Cookie 文件不存在：" + file + "。请在「设置 → 在线视频」中重新选择。", "cookie file missing: " + file);
            args.Add("--cookies");
            args.Add(file);
        }
        return args;
    }

    private static string? FindDownloadedFile(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        var candidates = new List<(string Path, long Size)>();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var name = Path.GetFileName(path);
            if (name.Contains(".part", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".temp", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (ext is not (".mp4" or ".mkv" or ".webm" or ".mov" or ".flv" or ".ts" or ".m4v" or ".3gp" or ".avi" or ".m4a"
                or ".mp3" or ".wav" or ".opus" or ".flac" or ".aac" or ".ogg")) continue;
            try { candidates.Add((path, new FileInfo(path).Length)); } catch { /* 忽略 */ }
        }
        return candidates.OrderByDescending(c => c.Size).Select(c => c.Path).FirstOrDefault();
    }

    private static long? ParseLong(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Equals("NA", StringComparison.OrdinalIgnoreCase) || t.Equals("None", StringComparison.OrdinalIgnoreCase) || t.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) return v;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)d;
        return null;
    }

    private static double? ParseDouble(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Equals("NA", StringComparison.OrdinalIgnoreCase) || t.Equals("None", StringComparison.OrdinalIgnoreCase) || t.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && !double.IsNaN(d) && !double.IsInfinity(d) && d >= 0) return d;
        return null;
    }
}
