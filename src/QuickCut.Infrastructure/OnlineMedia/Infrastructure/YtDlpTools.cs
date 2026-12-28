using System.Net.Http;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Services;
using Serilog;

namespace QuickCut.Infrastructure.OnlineMedia.Infrastructure;

/// <summary>
/// yt-dlp 可执行文件解析、版本检测与独立更新。
/// 查找顺序：设置里手动指定 → 数据目录 tools\yt-dlp（用户更新后的版本）→ 随包目录 tools\yt-dlp → 系统 PATH。
/// </summary>
public sealed class YtDlpTools : IYtDlpTools
{
    public const string DownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    private readonly AppPaths _paths;
    private readonly ILogger _logger;
    private string _overridePath = "";

    public YtDlpTools(AppPaths paths, ILogger logger)
    {
        _paths = paths;
        _logger = logger;
        YtDlpPath = Resolve("");
    }

    public string YtDlpPath { get; private set; }

    /// <summary>用户数据目录中的 yt-dlp（更新目标）。</summary>
    public string UserToolPath => Path.Combine(_paths.RootDirectory, "tools", "yt-dlp", "yt-dlp.exe");

    /// <summary>随应用分发的 yt-dlp。</summary>
    public string BundledToolPath => Path.Combine(AppContext.BaseDirectory, "tools", "yt-dlp", "yt-dlp.exe");

    public void Configure(string? overridePath)
    {
        _overridePath = (overridePath ?? "").Trim().Trim('"');
        YtDlpPath = Resolve(_overridePath);
        _logger.Debug("yt-dlp 解析：{Path}", YtDlpPath);
    }

    private string Resolve(string overridePath)
    {
        if (overridePath.Length > 0)
        {
            if (Path.IsPathRooted(overridePath) || overridePath.Contains(Path.DirectorySeparatorChar) || overridePath.Contains(Path.AltDirectorySeparatorChar))
            {
                try { return Path.GetFullPath(overridePath); } catch { return overridePath; }
            }
            return FindOnPath(overridePath) ?? overridePath;
        }
        if (File.Exists(UserToolPath)) return UserToolPath;
        if (File.Exists(BundledToolPath)) return BundledToolPath;
        return FindOnPath("yt-dlp.exe") ?? "yt-dlp";
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var raw in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                var candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch { /* 忽略 PATH 中的非法路径 */ }
        }
        return null;
    }

    public async Task<YtDlpVersionResult> DetectAsync(string? overridePath, CancellationToken ct = default)
    {
        var path = Resolve((overridePath ?? "").Trim().Trim('"'));
        var bundled = IsBundled(path);
        if (IsPathLike(path) && !File.Exists(path))
        {
            return new YtDlpVersionResult
            {
                Success = false, Path = path, IsBundled = bundled,
                ErrorMessage = "找不到 yt-dlp：" + path
            };
        }

        try
        {
            var run = await YtDlpProcess.RunAsync(path, new[] { "--version" }, timeoutMs: 15_000, ct: ct).ConfigureAwait(false);
            if (run.Cancelled) return new YtDlpVersionResult { Success = false, Path = path, ErrorMessage = "yt-dlp 检测已取消。" };
            if (run.TimedOut) return new YtDlpVersionResult { Success = false, Path = path, ErrorMessage = "yt-dlp 版本检测超时。" };
            var version = (run.StdOut ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (run.ExitCode != 0 || version.Length == 0)
            {
                var detail = OnlineErrorMapper.ExtractSummary(run.StdErr);
                return new YtDlpVersionResult
                {
                    Success = false, Path = path, IsBundled = bundled,
                    ErrorMessage = "yt-dlp 不可用" + (detail.Length > 0 ? "：" + detail : "（无法执行 --version）。")
                };
            }
            return new YtDlpVersionResult { Success = true, Path = path, Version = version, IsBundled = bundled };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "yt-dlp 检测失败：{Path}", path);
            return new YtDlpVersionResult { Success = false, Path = path, IsBundled = bundled, ErrorMessage = "yt-dlp 检测失败：" + ex.Message };
        }
    }

    public async Task<YtDlpVersionResult> UpdateAsync(CancellationToken ct = default)
    {
        var target = UserToolPath;
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(_paths.CacheTempDirectory, "yt-dlp-download-" + Guid.NewGuid().ToString("N")[..8] + ".exe");

        try
        {
            _logger.Information("开始更新 yt-dlp：{Url} → {Target}", DownloadUrl, target);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("QuickCut/1.0");
            using var response = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new YtDlpVersionResult
                {
                    Success = false, Path = target,
                    ErrorMessage = $"更新 yt-dlp 失败：下载服务器返回 {(int)response.StatusCode}。"
                };
            }
            await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await response.Content.CopyToAsync(fs, ct).ConfigureAwait(false);
            }

            // 验证下载到的新版本确实可执行
            var check = await YtDlpProcess.RunAsync(temp, new[] { "--version" }, timeoutMs: 20_000, ct: ct).ConfigureAwait(false);
            var version = check.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "";
            if (check.Cancelled) return new YtDlpVersionResult { Success = false, Path = target, ErrorMessage = "yt-dlp 更新已取消。" };
            if (check.ExitCode != 0 || version.Length == 0)
            {
                return new YtDlpVersionResult
                {
                    Success = false, Path = target,
                    ErrorMessage = "更新 yt-dlp 失败：下载的文件无法运行" + (OnlineErrorMapper.ExtractSummary(check.StdErr) is { Length: > 0 } d ? "：" + d : "。")
                };
            }

            File.Move(temp, target, overwrite: true);
            YtDlpPath = Resolve(_overridePath);
            _logger.Information("yt-dlp 更新完成：{Version}（{Path}）", version, target);
            return new YtDlpVersionResult { Success = true, Path = target, Version = version, IsBundled = false };
        }
        catch (OperationCanceledException)
        {
            return new YtDlpVersionResult { Success = false, Path = target, ErrorMessage = "yt-dlp 更新已取消。" };
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "yt-dlp 更新失败");
            return new YtDlpVersionResult { Success = false, Path = target, ErrorMessage = "更新 yt-dlp 失败：" + ex.Message };
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
        }
    }

    private bool IsBundled(string path)
    {
        try
        {
            return IsPathLike(path) &&
                   Path.GetFullPath(path).StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool IsPathLike(string path) =>
        Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar);
}
