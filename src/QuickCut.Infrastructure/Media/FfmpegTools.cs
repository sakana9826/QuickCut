using System.Text.RegularExpressions;
using QuickCut.Core.Abstractions;
using QuickCut.Infrastructure.Processes;
using Serilog;

namespace QuickCut.Infrastructure.Media;

public sealed partial class FfmpegTools : IFfmpegTools
{
    private readonly ILogger _logger;
    private string _ffmpegOverride = "";
    private string _ffprobeOverride = "";

    public string FfmpegPath { get; private set; } = "ffmpeg";
    public string FfprobePath { get; private set; } = "ffprobe";

    public FfmpegTools(ILogger logger)
    {
        _logger = logger;
        Configure(null, null);
    }

    public void Configure(string? ffmpegOverride, string? ffprobeOverride)
    {
        _ffmpegOverride = (ffmpegOverride ?? "").Trim().Trim('"');
        _ffprobeOverride = (ffprobeOverride ?? "").Trim().Trim('"');
        var resolved = Resolve(_ffmpegOverride, _ffprobeOverride);
        FfmpegPath = resolved.Ffmpeg;
        FfprobePath = resolved.Ffprobe;
        _logger.Debug("FFmpeg 工具解析：ffmpeg={Ffmpeg}, ffprobe={Ffprobe}", FfmpegPath, FfprobePath);
    }

    public async Task<ToolVersionResult> DetectAsync(string? ffmpegOverride, string? ffprobeOverride, CancellationToken ct = default)
    {
        var ff = (ffmpegOverride ?? "").Trim().Trim('"');
        var fp = (ffprobeOverride ?? "").Trim().Trim('"');
        var resolved = Resolve(ff, fp);
        bool isBundled = IsBundledPath(resolved.Ffmpeg);

        try
        {
            var ffmpegCheck = CheckExecutable(resolved.Ffmpeg, "ffmpeg");
            if (!ffmpegCheck.ok)
                return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = ffmpegCheck.error, IsBundled = isBundled };
            var ffprobeCheck = CheckExecutable(resolved.Ffprobe, "ffprobe");
            if (!ffprobeCheck.ok)
                return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = ffprobeCheck.error, IsBundled = isBundled };

            var r1 = await ProcessRunner.RunAsync(resolved.Ffmpeg, new[] { "-version" }, TimeSpan.FromSeconds(8), ct);
            var r2 = await ProcessRunner.RunAsync(resolved.Ffprobe, new[] { "-version" }, TimeSpan.FromSeconds(8), ct);
            if (r1.TimedOut || r2.TimedOut)
                return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = "检测超时，请检查 FFmpeg 路径。", IsBundled = isBundled };
            if (r1.ExitCode != 0 || r2.ExitCode != 0)
            {
                var err = FirstLine(r1.StdErr) ?? FirstLine(r2.StdErr) ?? "无法执行版本检测。";
                return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = "版本检测失败：" + err, IsBundled = isBundled };
            }

            var v1 = ParseVersion(r1.StdOut, "ffmpeg");
            var v2 = ParseVersion(r2.StdOut, "ffprobe");
            if (string.IsNullOrEmpty(v1) || string.IsNullOrEmpty(v2))
                return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = "路径可执行，但输出不像 FFmpeg/FFprobe。", IsBundled = isBundled };

            return new ToolVersionResult
            {
                Success = true,
                FfmpegPath = resolved.Ffmpeg,
                FfprobePath = resolved.Ffprobe,
                FfmpegVersion = v1,
                FfprobeVersion = v2,
                IsBundled = isBundled
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ToolVersionResult { Success = false, FfmpegPath = resolved.Ffmpeg, FfprobePath = resolved.Ffprobe, ErrorMessage = ex.Message, IsBundled = isBundled };
        }
    }

    private static (bool ok, string error) CheckExecutable(string path, string friendlyName)
    {
        if (Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar))
        {
            if (!File.Exists(path))
                return (false, $"找不到 {friendlyName}：{path}");
        }
        return (true, "");
    }

    [GeneratedRegex(@"version\s+(\S+)", RegexOptions.IgnoreCase)]
    private static partial Regex VersionRegex();

    private static string ParseVersion(string stdout, string toolName)
    {
        var line = FirstLine(stdout);
        if (line is null) return "";
        var m = VersionRegex().Match(line);
        return m.Success ? m.Groups[1].Value : "";
    }

    private static string? FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
    }

    private static bool IsBundledPath(string path)
    {
        try
        {
            var baseDir = Path.GetFullPath(AppContext.BaseDirectory);
            var full = Path.GetFullPath(path);
            return full.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase)
                   && full.Contains(Path.Combine("tools", "ffmpeg"), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static (string Ffmpeg, string Ffprobe) Resolve(string ffmpegOverride, string ffprobeOverride)
    {
        string ffmpeg = ResolveOne(ffmpegOverride, "ffmpeg");
        string ffprobe;
        if (!string.IsNullOrWhiteSpace(ffprobeOverride))
        {
            ffprobe = ResolveOne(ffprobeOverride, "ffprobe");
        }
        else
        {
            // 优先使用 ffmpeg 同目录的 ffprobe（自定义 ffmpeg 路径时尤其重要）
            var sibling = TrySibling(ffmpeg, "ffprobe.exe");
            ffprobe = sibling ?? ResolveOne("", "ffprobe");
        }
        return (ffmpeg, ffprobe);
    }

    private static string ResolveOne(string overridePath, string baseName)
    {
        var exeName = OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;
        if (!string.IsNullOrWhiteSpace(overridePath))
        {
            if (Path.IsPathRooted(overridePath) || overridePath.Contains(Path.DirectorySeparatorChar) || overridePath.Contains(Path.AltDirectorySeparatorChar))
            {
                try { return Path.GetFullPath(overridePath); } catch { return overridePath; }
            }
            // 仅填了命令名（如 ffmpeg）：先查 PATH，找到则返回绝对路径
            return FindOnPath(overridePath) ?? overridePath;
        }

        // 1) 随应用分发的内置 FFmpeg
        foreach (var relative in new[]
                 {
                     Path.Combine("tools", "ffmpeg", "bin", exeName),
                     Path.Combine("tools", "ffmpeg", exeName),
                     Path.Combine("ffmpeg", "bin", exeName),
                     exeName
                 })
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, relative);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        // 2) 系统 PATH
        return FindOnPath(exeName) ?? baseName;
    }

    private static string? TrySibling(string toolPath, string siblingExeName)
    {
        try
        {
            if (!Path.IsPathRooted(toolPath)) return null;
            var dir = Path.GetDirectoryName(toolPath);
            if (string.IsNullOrEmpty(dir)) return null;
            var candidate = Path.Combine(dir, siblingExeName);
            return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
        }
        catch
        {
            return null;
        }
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
            catch
            {
                // 忽略 PATH 中的非法路径
            }
        }
        return null;
    }
}
