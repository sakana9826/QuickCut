using System.Diagnostics;
using System.Text;

namespace QuickCut.Infrastructure.OnlineMedia.Infrastructure;

public sealed class YtDlpRunResult
{
    public int ExitCode { get; init; }
    public bool Cancelled { get; init; }
    public bool TimedOut { get; init; }
    public bool StartFailed { get; init; }
    public string StdOut { get; init; } = "";
    public string StdErr { get; init; } = "";
    public string LastErrorLine { get; init; } = "";
}

/// <summary>
/// yt-dlp 子进程封装：逐行回调 stdout/stderr（下载进度、合并阶段），取消时结束整个进程树，
/// 并保留输出尾部用于错误归类与日志。
/// </summary>
public static class YtDlpProcess
{
    private const int MaxCapturedChars = 400_000;

    public static async Task<YtDlpRunResult> RunAsync(
        string exePath,
        IReadOnlyList<string> args,
        Action<string>? onStdOut = null,
        Action<string>? onStdErr = null,
        bool captureStdOut = true,
        int timeoutMs = 0,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath()
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var lastError = "";
        var outLock = new object();

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            if (captureStdOut)
            {
                lock (outLock)
                {
                    if (stdout.Length < MaxCapturedChars) stdout.AppendLine(e.Data);
                }
            }
            try { onStdOut?.Invoke(e.Data); } catch { /* 回调异常不能影响进程读取 */ }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outLock)
            {
                if (stderr.Length < MaxCapturedChars) stderr.AppendLine(e.Data);
                if (e.Data.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) lastError = e.Data;
                else if (e.Data.Contains("ERROR:", StringComparison.OrdinalIgnoreCase) && lastError.Length == 0) lastError = e.Data;
            }
            try { onStdErr?.Invoke(e.Data); } catch { /* 忽略 */ }
        };

        try
        {
            process.Start();
        }
        catch (Exception ex)
        {
            return new YtDlpRunResult
            {
                ExitCode = -1,
                StartFailed = true,
                StdErr = ex.Message,
                LastErrorLine = "ERROR: " + ex.Message
            };
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = timeoutMs > 0 ? new CancellationTokenSource(timeoutMs) : null;
        using var linked = timeoutCts is null ? CancellationTokenSource.CreateLinkedTokenSource(ct) : CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var cancelled = false;
        var timedOut = false;
        using var reg = linked.Token.Register(() =>
        {
            if (ct.IsCancellationRequested) cancelled = true;
            else timedOut = true;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
        });

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // WaitForExitAsync 本身不抛取消（CancellationToken.None），这里仅防御
        }

        // 确保异步输出流已排空
        try { process.WaitForExit(); } catch { /* 忽略 */ }

        lock (outLock)
        {
            if (lastError.Length == 0 && stderr.Length > 0)
            {
                var lines = stderr.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                lastError = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)) ?? "";
            }
            return new YtDlpRunResult
            {
                ExitCode = process.HasExited ? process.ExitCode : -1,
                Cancelled = cancelled,
                TimedOut = timedOut,
                StdOut = stdout.ToString(),
                StdErr = stderr.ToString(),
                LastErrorLine = lastError
            };
        }
    }
}
