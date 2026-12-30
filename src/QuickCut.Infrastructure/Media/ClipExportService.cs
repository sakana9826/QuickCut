using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Processes;
using Serilog;

namespace QuickCut.Infrastructure.Media;

/// <summary>
/// 基于 FFmpeg Stream Copy 的批量导出：
/// - 按列表顺序串行执行，单个失败不阻断其他片段；
/// - 先写入同目录临时文件，ffprobe 校验通过后再原子重命名为正式文件；
/// - 不覆盖任何已有文件（含目录同名占位），冲突时自动追加后缀；
/// - 导出前把状态落库为 Exporting，成功/失败/取消分别落库。
/// </summary>
public sealed class ClipExportService : IClipExportService
{
    private readonly IQuickCutRepository _repo;
    private readonly IFfmpegTools _tools;
    private readonly IMediaAnalyzer _analyzer;
    private readonly ILogger _logger;
    private readonly IPreciseAudioExportService? _preciseAudio;

    public ClipExportService(IQuickCutRepository repo, IFfmpegTools tools, IMediaAnalyzer analyzer, ILogger logger, IPreciseAudioExportService? preciseAudio = null)
    {
        _repo = repo;
        _tools = tools;
        _analyzer = analyzer;
        _logger = logger;
        _preciseAudio = preciseAudio;
    }

    public async Task<ExportBatchResult> ExportBatchAsync(
        VideoItem video,
        IReadOnlyList<ClipItem> clips,
        string outputDirectory,
        IProgress<ExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var ordered = clips.OrderBy(c => c.Number).ToList();
        int total = ordered.Count;
        if (total == 0)
        {
            return new ExportBatchResult();
        }

        var outputDir = PathSafety.NormalizeDirectory(outputDirectory);
        var results = new List<ClipExportResult>();
        int success = 0, failed = 0, cancelled = 0, alreadyExported = 0;
        bool wasCancelled = false;

        // 输出目录检查
        string? dirError = null;
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            dirError = "尚未设置输出文件夹。";
        }
        else if (PathSafety.AreSameDirectory(outputDir, Path.GetDirectoryName(video.FilePath) ?? ""))
        {
            dirError = "输出文件夹不能与源视频所在文件夹相同（避免覆盖源素材）。";
        }
        else
        {
            try { Directory.CreateDirectory(outputDir); }
            catch (Exception ex) { dirError = "无法创建输出文件夹：" + ex.Message; }
        }

        if (dirError is not null)
        {
            return await FailAllAsync(video, ordered, dirError, outputDir, progress, ct);
        }

        // 源视频媒体分析（一次性）
        MediaAnalysis? analysis = null;
        string? analysisError = null;
        try
        {
            analysis = await _analyzer.AnalyzeAsync(video.FilePath, ct);
        }
        catch (OperationCanceledException)
        {
            return await CancelRemainingAsync(video, ordered, 0, results, outputDir, progress, ct);
        }
        catch (Exception ex)
        {
            analysisError = ex.Message;
        }

        if (analysis is null)
        {
            var batchError = "无法读取源视频：" + analysisError;
            return await FailAllAsync(video, ordered, batchError, outputDir, progress, ct);
        }

        var sourceInfo = analysis.Info;
        // 纯音频素材（仅音频模式下载的音频 / 无视频流的音频文件）：走音频流复制截取，不做关键帧对齐与视频帧数限制
        bool audioOnly = sourceInfo.IsAudioOnly || video.IsAudioOnly;
        var tempFilesToClean = new List<string>();

        for (int i = 0; i < ordered.Count; i++)
        {
            var clip = ordered[i];

            if (clip.ExportStatus == ClipExportStatus.Exported)
            {
                alreadyExported++;
                continue;
            }

            if (ct.IsCancellationRequested)
            {
                // 只取消尚未执行的任务；已成功导出的片段不动
                wasCancelled = true;
                for (int k = i; k < ordered.Count; k++)
                {
                    var rest = ordered[k];
                    if (rest.ExportStatus == ClipExportStatus.Exported) { alreadyExported++; continue; }
                    await MarkAsync(rest, ClipExportStatus.Cancelled, "已取消导出（任务尚未开始）", null, ct: CancellationToken.None);
                    // 未开始的片段此前尚未生成临时文件
                    results.Add(new ClipExportResult
                    {
                        ClipId = rest.Id, ClipNumber = rest.Number, RequestedFileName = rest.FileName,
                        FinalFileName = rest.FileName, Cancelled = true
                    });
                    cancelled++;
                }
                break;
            }

            var originalFileName = clip.FileName;
            string? tempPath = null;
            var sw = Stopwatch.StartNew();
            try
            {
                // 1) 范围规划：视频按关键帧向外对齐；音频没有关键帧，直接取请求区间（精度受音频编码帧限制）
                var plan = audioOnly
                    ? AudioClipPlanner.Plan(clip.StartMs, clip.EndMs, sourceInfo.DurationMs)
                    : KeyframeExportPlanner.Plan(clip.StartMs, clip.EndMs, analysis.KeyframesMs, sourceInfo.DurationMs);
                if (plan.ActualEndMs <= plan.ActualStartMs)
                    throw new InvalidOperationException("片段的实际导出范围无效（结束时间不晚于开始时间）。");

                clip.ActualStartMs = plan.ActualStartMs;
                clip.ActualEndMs = plan.ActualEndMs;

                // 2) 导出时再次检查文件名冲突（例如导出期间外部新建了同名文件）
                bool renamedAtStart = await ResolveExportFileNameAsync(clip, outputDir, CancellationToken.None);
                if (renamedAtStart)
                {
                    progress?.Report(new ExportProgress
                    {
                        ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                        TotalCount = total, CompletedCount = i, ClipFraction = 0,
                        OverallFraction = (double)i / total,
                        Message = $"文件名冲突，已自动改为 {clip.FileName}"
                    });
                }

                // 3) 临时文件路径同目录，确保最终重命名是原子操作
                var ext = Path.GetExtension(clip.FileName);
                var stem = Path.GetFileNameWithoutExtension(clip.FileName);
                tempPath = Path.Combine(outputDir, $"{stem}.quickcut-tmp-{Guid.NewGuid():N}{ext}");
                tempFilesToClean.Add(tempPath);

                // 4) 落库为“正在导出” + 临时文件路径（异常退出后可清理/恢复为失败）
                clip.TempPath = tempPath;
                clip.ExportError = null;
                clip.UpdatedAt = DateTimeOffset.Now;
                await MarkAsync(clip, ClipExportStatus.Exporting, null, tempPath, ct: CancellationToken.None);

                progress?.Report(new ExportProgress
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                    TotalCount = total, CompletedCount = i, ClipFraction = 0,
                    OverallFraction = (double)i / total, Status = ClipExportStatus.Exporting,
                    Message = $"正在导出 {clip.Number:000} · {clip.FileName}"
                });

                _logger.Information("开始导出 {Clip} [{Start} → {End}] => {Temp}",
                    clip.FileName, plan.ActualStartMs, plan.ActualEndMs, tempPath);

                // 5) 视频：计算要复制的真实帧数（关键帧前导帧补偿）后 Stream Copy；音频：音频流复制截取
                int playableFrames = 0;
                int framesToCopy = 0;
                if (!audioOnly)
                {
                    var (frames, leadingFrames) = CountClipFrames(analysis, plan);
                    playableFrames = frames;
                    if (playableFrames <= 0)
                        throw new ExportException("标记范围内没有可导出的视频帧。");
                    framesToCopy = playableFrames + leadingFrames;
                }

                if (audioOnly)
                {
                    try
                    {
                        await RunFfmpegAsync(clip, sourceInfo, plan, 0, tempPath, i, total, progress, ct, audioOnly: true);
                    }
                    catch (ExportException) when (_preciseAudio is not null && !ct.IsCancellationRequested)
                    {
                        // 音频流复制失败且已注册精确重编码扩展：清理临时文件后改用扩展实现重编码截取
                        _logger.Warning("音频流复制失败，改用精确重编码扩展：{Clip}", clip.FileName);
                        if (tempPath is not null) TryDeleteFile(tempPath, tempFilesToClean);
                        bool ok = await _preciseAudio.TryExportAsync(sourceInfo.FilePath, plan.ActualStartMs, plan.ActualEndMs, tempPath!, ct);
                        if (!ok) throw;
                        if (tempPath is not null) tempFilesToClean.Add(tempPath);
                    }
                }
                else
                {
                    await RunFfmpegAsync(clip, sourceInfo, plan, framesToCopy, tempPath, i, total, progress, ct);
                }
                ct.ThrowIfCancellationRequested();

                // 6) 校验临时文件
                var expectedDuration = plan.ActualDurationMs;
                await VerifyTempFileAsync(tempPath!, sourceInfo, expectedDuration, playableFrames, ct, audioOnly);
                ct.ThrowIfCancellationRequested();

                // 7) 原子改名到正式文件（若此刻又冲突，继续追加后缀，绝不覆盖）
                bool renamedAtMove = await MoveToFinalAsync(clip, tempPath!, outputDir, ct);
                tempFilesToClean.Remove(tempPath!);
                tempPath = null;

                clip.ExportStatus = ClipExportStatus.Exported;
                clip.ExportError = null;
                clip.TempPath = null;
                clip.ExportedAt = DateTimeOffset.Now;
                clip.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateClipAsync(clip, null, CancellationToken.None);

                var finalInfo = new FileInfo(Path.Combine(outputDir, clip.FileName));
                long bytes = finalInfo.Exists ? finalInfo.Length : 0;
                success++;
                results.Add(new ClipExportResult
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, RequestedFileName = originalFileName,
                    FinalFileName = clip.FileName, Success = true,
                    FileNameAdjusted = renamedAtStart || renamedAtMove || !string.Equals(originalFileName, clip.FileName, StringComparison.Ordinal),
                    OutputBytes = bytes
                });

                _logger.Information("导出成功 {Clip}（{Bytes} 字节，{Elapsed} ms）", clip.FileName, bytes, sw.ElapsedMilliseconds);
                progress?.Report(new ExportProgress
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                    TotalCount = total, CompletedCount = i + 1, ClipFraction = 1,
                    OverallFraction = (double)(i + 1) / total, Status = ClipExportStatus.Exported,
                    Message = $"已导出 {clip.FileName}"
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 取消：清理当前任务的临时文件，当前片段标记“已取消”
                if (tempPath is not null) TryDeleteFile(tempPath, tempFilesToClean);
                wasCancelled = true;
                clip.TempPath = null;
                clip.ExportError = "已取消导出";
                clip.UpdatedAt = DateTimeOffset.Now;
                await MarkAsync(clip, ClipExportStatus.Cancelled, "已取消导出", null, ct: CancellationToken.None);
                cancelled++;
                results.Add(new ClipExportResult
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, RequestedFileName = originalFileName,
                    FinalFileName = clip.FileName, Cancelled = true
                });
                progress?.Report(new ExportProgress
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                    TotalCount = total, CompletedCount = i, ClipFraction = 0,
                    OverallFraction = (double)(i + 1) / total, Status = ClipExportStatus.Cancelled,
                    Message = $"已取消 · {clip.FileName}"
                });

                for (int k = i + 1; k < ordered.Count; k++)
                {
                    var rest = ordered[k];
                    if (rest.ExportStatus == ClipExportStatus.Exported) { alreadyExported++; continue; }
                    await MarkAsync(rest, ClipExportStatus.Cancelled, "已取消导出（任务尚未开始）", null, ct: CancellationToken.None);
                    cancelled++;
                    results.Add(new ClipExportResult
                    {
                        ClipId = rest.Id, ClipNumber = rest.Number, RequestedFileName = rest.FileName,
                        FinalFileName = rest.FileName, Cancelled = true
                    });
                }
                break;
            }
            catch (Exception ex)
            {
                // 失败：清理临时文件，标记失败原因；不阻断后续片段
                if (tempPath is not null) TryDeleteFile(tempPath, tempFilesToClean);
                string message = ex is ExportException ? ex.Message : "导出失败：" + ex.Message;
                _logger.Error(ex, "导出失败 {Clip}: {Message}", clip.FileName, message);

                clip.TempPath = null;
                clip.ExportError = message.Length > 900 ? message[..900] + "…" : message;
                clip.UpdatedAt = DateTimeOffset.Now;
                await MarkAsync(clip, ClipExportStatus.Failed, clip.ExportError, null, ct: CancellationToken.None);
                failed++;
                results.Add(new ClipExportResult
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, RequestedFileName = originalFileName,
                    FinalFileName = clip.FileName, Error = clip.ExportError
                });
                progress?.Report(new ExportProgress
                {
                    ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                    TotalCount = total, CompletedCount = i, ClipFraction = 0,
                    OverallFraction = (double)(i + 1) / total, Status = ClipExportStatus.Failed,
                    Message = $"导出失败 · {clip.FileName}"
                });
            }
        }

        // 保底清理本次批次中残留的临时文件（绝不触碰已导出文件）
        foreach (var temp in tempFilesToClean.ToList())
        {
            if (File.Exists(temp)) TryDeleteFile(temp, tempFilesToClean);
        }

        return new ExportBatchResult
        {
            Items = results,
            SuccessCount = success,
            FailedCount = failed,
            CancelledCount = cancelled,
            AlreadyExportedCount = alreadyExported,
            WasCancelled = wasCancelled
        };
    }

    private sealed class ExportException : Exception
    {
        public ExportException(string message) : base(message) { }
    }

    private async Task<ExportBatchResult> FailAllAsync(
        VideoItem video, IReadOnlyList<ClipItem> ordered, string error, string outputDir,
        IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        _logger.Error("导出批次无法开始 {Video}: {Error}", video.FileName, error);
        var results = new List<ClipExportResult>();
        int alreadyExported = 0;
        int failed = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            var clip = ordered[i];
            if (clip.ExportStatus == ClipExportStatus.Exported) { alreadyExported++; continue; }
            clip.TempPath = null;
            clip.ExportError = error;
            clip.UpdatedAt = DateTimeOffset.Now;
            await MarkAsync(clip, ClipExportStatus.Failed, error, null, ct: CancellationToken.None);
            failed++;
            results.Add(new ClipExportResult
            {
                ClipId = clip.Id, ClipNumber = clip.Number, RequestedFileName = clip.FileName,
                FinalFileName = clip.FileName, Error = error
            });
            progress?.Report(new ExportProgress
            {
                ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                TotalCount = ordered.Count, CompletedCount = i + 1, ClipFraction = 1,
                OverallFraction = (double)(i + 1) / ordered.Count, Status = ClipExportStatus.Failed,
                Message = "导出失败 · " + clip.FileName
            });
        }
        return new ExportBatchResult
        {
            Items = results, FailedCount = failed, AlreadyExportedCount = alreadyExported, BatchError = error
        };
    }

    private async Task<ExportBatchResult> CancelRemainingAsync(
        VideoItem video, IReadOnlyList<ClipItem> ordered, int startIndex, List<ClipExportResult> results,
        string outputDir, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        int cancelled = 0, alreadyExported = 0;
        for (int i = startIndex; i < ordered.Count; i++)
        {
            var clip = ordered[i];
            if (clip.ExportStatus == ClipExportStatus.Exported) { alreadyExported++; continue; }
            clip.TempPath = null;
            await MarkAsync(clip, ClipExportStatus.Cancelled, "已取消导出", null, ct: CancellationToken.None);
            cancelled++;
            results.Add(new ClipExportResult
            {
                ClipId = clip.Id, ClipNumber = clip.Number, RequestedFileName = clip.FileName,
                FinalFileName = clip.FileName, Cancelled = true
            });
        }
        return new ExportBatchResult
        {
            Items = results, CancelledCount = cancelled, AlreadyExportedCount = alreadyExported, WasCancelled = true
        };
    }

    private async Task MarkAsync(ClipItem clip, ClipExportStatus status, string? error, string? tempPath, CancellationToken ct)
    {
        clip.ExportStatus = status;
        clip.ExportError = error;
        clip.TempPath = tempPath;
        await _repo.UpdateClipAsync(clip, null, ct);
    }

    /// <summary>若当前文件名被占用（磁盘文件/目录或数据库内其他片段），追加 _2、_3… 并返回是否改名。</summary>
    private async Task<bool> ResolveExportFileNameAsync(ClipItem clip, string outputDir, CancellationToken ct)
    {
        var others = (await _repo.GetAllClipsAsync(ct))
            .Where(c => c.Id != clip.Id)
            .Select(c => c.FileName)
            .ToList();
        bool Taken(string name)
        {
            if (others.Any(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))) return true;
            var p = Path.Combine(outputDir, name);
            return File.Exists(p) || Directory.Exists(p);
        }

        if (!Taken(clip.FileName)) return false;
        for (int suffix = 2; suffix <= 9999; suffix++)
        {
            var candidate = FileNameService.WithSuffix(clip.FileName, suffix);
            if (!Taken(candidate))
            {
                clip.FileName = candidate;
                return true;
            }
        }
        throw new IOException("无法为片段生成不冲突的文件名（已尝试 9998 个后缀）。");
    }

    private async Task<bool> MoveToFinalAsync(ClipItem clip, string tempPath, string outputDir, CancellationToken ct)
    {
        var others = (await _repo.GetAllClipsAsync(ct))
            .Where(c => c.Id != clip.Id)
            .Select(c => c.FileName)
            .ToList();
        bool adjusted = false;

        for (int attempt = 0; attempt < 10000; attempt++)
        {
            var finalPath = Path.Combine(outputDir, clip.FileName);
            bool nameTakenInDb = others.Any(n => string.Equals(n, clip.FileName, StringComparison.OrdinalIgnoreCase));
            if (nameTakenInDb)
            {
                RenameWithNextSuffix(clip, ref adjusted);
                continue;
            }
            if (File.Exists(finalPath) || Directory.Exists(finalPath))
            {
                RenameWithNextSuffix(clip, ref adjusted);
                continue;
            }
            try
            {
                File.Move(tempPath, finalPath, overwrite: false);
                clip.ExportedPath = finalPath;
                return adjusted;
            }
            catch (IOException) when (File.Exists(finalPath) || Directory.Exists(finalPath))
            {
                RenameWithNextSuffix(clip, ref adjusted);
            }
            catch (IOException ex)
            {
                throw new ExportException("无法写入最终文件：" + ex.Message);
            }
        }
        throw new ExportException("重命名到最终文件时持续发生冲突，已放弃。");
    }

    private static void RenameWithNextSuffix(ClipItem clip, ref bool adjusted)
    {
        clip.FileName = FileNameService.WithSuffix(clip.FileName, 2);
        adjusted = true;
    }

    // ---------------- FFmpeg 执行 ----------------

    /// <summary>统计 [ActualStartMs, ActualEndMs) 内的真实帧数，并返回起始关键帧的前导帧数量。</summary>
    private static (int PlayableFrames, int LeadingFrames) CountClipFrames(MediaAnalysis analysis, KeyframePlan plan)
    {
        var frames = analysis.FrameTimestampsMs;
        int leading = 0;
        if (analysis.KeyframeLeadingFrames.TryGetValue(plan.ActualStartMs, out var lead) && lead > 0)
            leading = lead;

        if (frames.Count == 0)
        {
            // 极少数容器无法列出逐帧时间戳时的兜底：按平均帧率估算
            double fps = analysis.Info.AvgFps > 0 ? analysis.Info.AvgFps : 25.0;
            int est = (int)Math.Round(plan.ActualDurationMs / 1000.0 * fps);
            return (Math.Max(0, est), 0);
        }

        int startIdx = FrameTimeline.IndexAtOrAfter(frames, plan.ActualStartMs);
        if (startIdx < 0) return (0, leading);
        int endIdx = FrameTimeline.IndexAtOrAfter(frames, plan.ActualEndMs);
        if (endIdx < 0) endIdx = frames.Count;
        return (Math.Max(0, endIdx - startIdx), leading);
    }

    private async Task RunFfmpegAsync(
        ClipItem clip, MediaInfo source, KeyframePlan plan, int framesToCopy, string tempPath,
        int index, int total, IProgress<ExportProgress>? progress, CancellationToken ct, bool audioOnly = false)
    {
        var ffmpeg = _tools.FfmpegPath;
        var args = audioOnly
            ? BuildAudioFfmpegArguments(source, plan, tempPath)
            : BuildFfmpegArguments(source, plan, framesToCopy, tempPath);
        var expectedMs = Math.Max(1, plan.ActualDurationMs);

        var psi = new ProcessStartInfo
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                throw new ExportException("无法启动 FFmpeg。");
        }
        catch (ExportException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ExportException($"无法启动 FFmpeg（{ffmpeg}）：{ex.Message}。请到「设置」检查 FFmpeg 路径。");
        }

        var stderrTask = process.StandardError.ReadToEndAsync();

        // 取消时先尝试发送 q 让 FFmpeg 优雅退出，1.2 秒内未退出再结束进程树
        using var reg = ct.Register(() =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (process.HasExited) return;
                    try
                    {
                        await process.StandardInput.WriteLineAsync("q");
                        await process.StandardInput.FlushAsync();
                    }
                    catch { }
                    await Task.Delay(1200).ConfigureAwait(false);
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch { }
            });
        });

        try
        {
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (ct.IsCancellationRequested) break;
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan("out_time_us=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var outUs) && outUs >= 0)
                {
                    double clipFraction = Math.Clamp(outUs / 1000.0 / expectedMs, 0, 0.995);
                    progress?.Report(new ExportProgress
                    {
                        ClipId = clip.Id, ClipNumber = clip.Number, FileName = clip.FileName,
                        TotalCount = total, CompletedCount = index, ClipFraction = clipFraction,
                        OverallFraction = (index + clipFraction) / total, Status = ClipExportStatus.Exporting,
                        Message = $"正在导出 {clip.Number:000} · {clip.FileName}"
                    });
                }
            }
        }
        catch (IOException)
        {
            // 进程被结束时的管道中断
        }

        string stderr = "";
        try { stderr = await stderrTask.ConfigureAwait(false); } catch { }

        if (ct.IsCancellationRequested)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            throw new OperationCanceledException(ct);
        }

        await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var reason = SummarizeStderr(stderr);
            _logger.Warning("FFmpeg 退出码 {Code}: {Args}\n{Stderr}", process.ExitCode, string.Join(" ", args.Select(QuoteForLog)), stderr);
            if (IsDiskFull(stderr))
                throw new ExportException($"磁盘空间不足，无法写入导出文件。请清理输出磁盘空间或更换输出文件夹后重试。（FFmpeg：{reason}）");
            throw new ExportException($"FFmpeg 导出失败（退出码 {process.ExitCode}）：{reason}");
        }
    }

    /// <summary>
    /// 构造 FFmpeg Stream Copy 参数（public 便于单元测试断言绝不包含重编码选项）。
    /// 截取策略：
    ///   1. 从规划好的关键帧时间点 -ss 快速定位（不重新编码）；
    ///   2. 用 -frames:v 精确限制视频帧数（真实帧数 + 开放 GOP 前导帧补偿），避免 -t 按 DTS 截断产生多余帧；
    ///   3. -shortest 让音频随视频结束，保持音画时长一致；
    ///   4. 不使用 -avoid_negative_ts make_zero：它在 MP4/MOV 含 B 帧时会把视频整体后移，造成音画不同步。
    /// </summary>
    public static IReadOnlyList<string> BuildFfmpegArguments(MediaInfo source, KeyframePlan plan, int framesToCopy, string tempOutputPath)
    {
        var startSec = (Math.Max(0, plan.ActualStartMs) / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        var ext = Path.GetExtension(tempOutputPath).ToLowerInvariant();
        if (framesToCopy < 1) framesToCopy = 1;

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostats",
            "-progress", "pipe:1", "-y",
            "-ss", startSec,
            "-i", source.FilePath,
            "-map", "0:v:0",
            "-map", "0:a:0?",
            "-c", "copy",
            "-sn", "-dn",
            "-map_chapters", "-1",
            "-frames:v", framesToCopy.ToString(CultureInfo.InvariantCulture),
            "-shortest"
        };

        if (ext is ".mp4" or ".mov" or ".m4v")
            args.AddRange(new[] { "-movflags", "+faststart" });

        args.Add(tempOutputPath);
        return args;
    }

    /// <summary>
    /// 构造音频片段截取参数（public 便于单元测试断言绝不包含视频映射与视频编码选项）：
    /// 只映射音频流并做音频流复制（-vn -map 0:a:0 -c:a copy），不重编码、不带视频流。
    /// </summary>
    public static IReadOnlyList<string> BuildAudioFfmpegArguments(MediaInfo source, KeyframePlan plan, string tempOutputPath)
    {
        var startSec = (Math.Max(0, plan.ActualStartMs) / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        var durationSec = (Math.Max(1, plan.ActualDurationMs) / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
        return new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-nostats",
            "-progress", "pipe:1", "-y",
            "-ss", startSec,
            "-i", source.FilePath,
            "-vn",
            "-map", "0:a:0",
            "-c:a", "copy",
            "-sn", "-dn",
            "-map_chapters", "-1",
            "-t", durationSec,
            tempOutputPath
        };
    }

    // ---------------- 校验 ----------------

    private async Task VerifyTempFileAsync(string tempPath, MediaInfo source, long expectedDurationMs, int expectedPlayableFrames, CancellationToken ct, bool audioOnly = false)
    {
        if (!File.Exists(tempPath))
            throw new ExportException("导出校验失败：FFmpeg 未生成临时文件。");
        if (new FileInfo(tempPath).Length <= 0)
            throw new ExportException("导出校验失败：临时文件为空。");

        MediaInfo output;
        try
        {
            output = await _analyzer.ProbeAsync(tempPath, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new ExportException("导出校验失败：生成的文件无法被 FFprobe 解析（" + ex.Message + "）。");
        }

        if (!string.Equals(output.VideoCodec, source.VideoCodec, StringComparison.OrdinalIgnoreCase))
            throw new ExportException($"导出校验失败：视频编码发生变化（源 {source.VideoCodec}，输出 {output.VideoCodec}）。");

        if (source.HasAudio)
        {
            if (!output.HasAudio)
                throw new ExportException("导出校验失败：源视频有音轨，但导出文件没有音轨。");
            if (!string.Equals(output.AudioCodec, source.AudioCodec, StringComparison.OrdinalIgnoreCase))
                throw new ExportException($"导出校验失败：音频编码发生变化（源 {source.AudioCodec}，输出 {output.AudioCodec}）。");
        }

        long tolerance = Math.Clamp((long)(expectedDurationMs * 0.05), 250, 1500);
        long diff = Math.Abs(output.DurationMs - expectedDurationMs);
        if (diff > tolerance)
            throw new ExportException($"导出校验失败：文件时长异常（预期 {expectedDurationMs} ms，实际 {output.DurationMs} ms，偏差 {diff} ms）。");

        // 校验确实有可解码的包（视频包数 > 0；源有音轨时音轨包数 > 0）
        var probe = _tools.FfprobePath;
        var result = await ProcessRunner.RunAsync(probe, new[]
        {
            "-v", "error", "-print_format", "json", "-count_packets", "-show_entries", "stream=codec_type,nb_read_packets", tempPath
        }, TimeSpan.FromSeconds(45), ct);
        // 取消导致 ffprobe 被结束时必须按取消处理（而不是误报“校验失败”）
        if (result.Cancelled || ct.IsCancellationRequested)
            throw new OperationCanceledException("导出校验已取消。", ct);
        if (result.TimedOut || result.ExitCode != 0)
            throw new ExportException("导出校验失败：无法统计导出文件的媒体包数量。");

        long videoPackets = 0, audioPackets = 0;
        try
        {
            using var doc = JsonDocument.Parse(result.StdOut);
            if (doc.RootElement.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    var type = s.TryGetProperty("codec_type", out var t) ? t.GetString() : null;
                    long packets = 0;
                    if (s.TryGetProperty("nb_read_packets", out var n))
                    {
                        if (n.ValueKind == JsonValueKind.String) long.TryParse(n.GetString(), out packets);
                        else if (n.ValueKind == JsonValueKind.Number) n.TryGetInt64(out packets);
                    }
                    if (type == "video") videoPackets += packets;
                    else if (type == "audio") audioPackets += packets;
                }
            }
        }
        catch (Exception ex)
        {
            throw new ExportException("导出校验失败：解析媒体包统计异常（" + ex.Message + "）。");
        }

        if (audioOnly)
        {
            if (source.HasAudio && audioPackets <= 0)
                throw new ExportException("导出校验失败：导出文件中没有音频帧。");
            if (videoPackets > 0)
                throw new ExportException("导出校验失败：音频片段中不应包含视频流。");
            return;
        }
        if (videoPackets <= 0)
            throw new ExportException("导出校验失败：导出文件中没有视频帧。");
        if (expectedPlayableFrames > 0 && videoPackets < expectedPlayableFrames)
            throw new ExportException($"导出校验失败：视频帧数不足（预期至少 {expectedPlayableFrames} 帧，实际 {videoPackets} 帧）。");
        if (source.HasAudio && audioPackets <= 0)
            throw new ExportException("导出校验失败：导出文件中没有音频帧。");
    }

    /// <summary>识别 FFmpeg 因为磁盘写满/配额不足而失败的典型输出，给出用户能看懂的明确原因。</summary>
    internal static bool IsDiskFull(string stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return false;
        return stderr.Contains("No space left on device", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("There is not enough space", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Disk full", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("ENOSPC", StringComparison.OrdinalIgnoreCase);
    }

    internal static string SummarizeStderr(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "FFmpeg 未提供错误信息。";
        var lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        if (lines.Count == 0) return "FFmpeg 未提供错误信息。";
        var tail = string.Join(" | ", lines.TakeLast(3));
        return tail.Length > 500 ? tail[..500] + "…" : tail;
    }

    private static string QuoteForLog(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    private void TryDeleteFile(string path, List<string> tempFilesToClean)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            tempFilesToClean.Remove(path);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "清理临时文件失败 {Path}", path);
        }
    }
}
