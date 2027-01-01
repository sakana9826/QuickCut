using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

/// <summary>任务「确认处理」的导出进度（百分比 0–100）。</summary>
public sealed record TaskExportProgress(
    int VideoIndex,
    int VideoTotal,
    string VideoName,
    string StageText,
    double ClipPercent,
    double OverallPercent,
    string Detail);

public sealed record TaskExportSummary(
    bool Success,
    bool Cancelled,
    string OutputDirectory,
    int VideosExported,
    int VideosFailed,
    int VideosSkipped,
    int ClipsExported,
    int FullVideosExported,
    IReadOnlyList<string> Failures)
{
    public string Message { get; init; } = "";
}

/// <summary>
/// 任务级统一导出（「确认处理」）：
/// - 只处理已经点过「保留 / 放弃」的视频（ResultKind != None）；未选择的跳过；
/// - 放弃原片段（trimmed）：把筛选片段导出到输出文件夹；没有片段时该视频不产生任何文件；
/// - 保留原片段（full_saved）：筛选片段 + 完整原视频（只读复制，不移动/重命名/删除原文件）都导出到输出文件夹；
/// - 输出文件夹里已有且校验通过的输出直接复用，不重复生成；决定改变后再确认处理只补缺失的输出；
/// - 只有该视频当前决定的全部必要输出都落盘，才写 ExportedResultKind / ExportedAt / OutputFilePath；
///   失败或取消保持「待确认处理」，可再次点击「确认处理」恢复（已成功的输出不会重复生成）。
/// </summary>
public sealed class TaskExportService
{
    private enum VideoOutcome { Exported, Skipped, Failed, Cancelled }

    private readonly IQuickCutRepository _repo;
    private readonly IClipExportService _clipExporter;
    private readonly IFullVideoExportService _fullExporter;

    public TaskExportService(IQuickCutRepository repo, IClipExportService clipExporter, IFullVideoExportService fullExporter)
    {
        _repo = repo;
        _clipExporter = clipExporter;
        _fullExporter = fullExporter;
    }

    public async Task<TaskExportSummary> ExportAsync(
        IReadOnlyList<VideoItem> videos,
        string outputDirectory,
        IProgress<TaskExportProgress>? progress = null,
        CancellationToken ct = default)
    {
        var outDir = PathSafety.NormalizeDirectory(outputDirectory);
        if (string.IsNullOrWhiteSpace(outDir))
            return Fail("还没有选择输出文件夹。", "", Array.Empty<string>());

        var targets = videos.Where(v => v.IsTrimFinished).OrderBy(v => v.SortIndex).ToList();
        if (targets.Count == 0)
            return Fail("这个任务还没有视频选择「保留 / 放弃」原片段，请先进入任务完成粗剪。", outDir, Array.Empty<string>());

        try
        {
            Directory.CreateDirectory(outDir);
        }
        catch (Exception ex)
        {
            return Fail("无法创建输出文件夹：" + ex.Message, outDir, Array.Empty<string>());
        }

        var failures = new List<string>();
        int total = targets.Count;
        int exportedVideos = 0, failedVideos = 0, skippedVideos = 0, exportedClips = 0, exportedFull = 0;
        bool cancelled = false;

        for (int idx = 0; idx < total; idx++)
        {
            if (ct.IsCancellationRequested) { cancelled = true; break; }
            var video = targets[idx];
            double overallBase = (double)idx / total;
            void Report(string stageText, double fraction, string? detail = null)
            {
                progress?.Report(new TaskExportProgress(
                    idx, total, video.FileName, stageText,
                    Math.Clamp(fraction, 0, 1) * 100,
                    Math.Clamp(overallBase + Math.Clamp(fraction, 0, 1) / total, 0, 1) * 100,
                    detail ?? ""));
            }

            (VideoOutcome outcome, int clipsCount, int fullCount, string? failure) result;
            try
            {
                result = await ProcessVideoAsync(video, outDir, Report, ct);
            }
            catch (OperationCanceledException)
            {
                await MarkNotExportedAsync(video, "已取消导出，可再次点击「确认处理」继续");
                cancelled = true;
                Report("已取消", 1);
                break;
            }
            catch (Exception ex)
            {
                string reason = "导出异常：" + ex.Message;
                await MarkFailedAsync(video, reason);
                failures.Add($"{video.FileName}：{reason}");
                failedVideos++;
                Report("未成功", 1);
                continue;
            }

            exportedClips += result.clipsCount;
            exportedFull += result.fullCount;
            switch (result.outcome)
            {
                case VideoOutcome.Exported:
                    exportedVideos++;
                    Report("已完成", 1);
                    break;
                case VideoOutcome.Skipped:
                    skippedVideos++;
                    Report("已在目标文件夹", 1);
                    break;
                case VideoOutcome.Failed:
                    failedVideos++;
                    failures.Add($"{video.FileName}：{result.failure ?? "导出未完成"}");
                    Report("未成功", 1);
                    break;
                case VideoOutcome.Cancelled:
                    cancelled = true;
                    Report("已取消", 1);
                    break;
            }
            if (result.outcome == VideoOutcome.Cancelled) break;
        }

        bool success = !cancelled && failedVideos == 0;
        return new TaskExportSummary(success, cancelled, outDir, exportedVideos, failedVideos, skippedVideos, exportedClips, exportedFull, failures)
        {
            Message = BuildMessage(outDir, cancelled, exportedVideos, failedVideos, skippedVideos, exportedClips, exportedFull, failures)
        };
    }

    private async Task<(VideoOutcome Outcome, int ClipsCount, int FullCount, string? Failure)> ProcessVideoAsync(
        VideoItem video, string outDir, Action<string, double, string?> report, CancellationToken ct)
    {
        report("准备导出", 0, null);

        if (string.IsNullOrWhiteSpace(video.FilePath) || !File.Exists(video.FilePath))
        {
            string reason = "找不到原始视频文件：" + video.FilePath;
            await MarkFailedAsync(video, reason);
            return (VideoOutcome.Failed, 0, 0, reason);
        }

        bool needFull = video.ResultKind == VideoResultKind.FullSaved;
        var clips = (await _repo.GetClipsAsync(video.Id, CancellationToken.None)).OrderBy(c => c.Number).ToList();

        // 1) 筛选片段：只保留「已导出且文件就在本次输出文件夹里」的片段，其余重置后重新导出到本次输出文件夹
        bool resetAny = false;
        foreach (var clip in clips)
        {
            if (ClipInDirectory(clip, outDir)) continue;
            bool pristine = clip.ExportStatus == ClipExportStatus.NotExported
                && string.IsNullOrEmpty(clip.ExportedPath) && clip.ExportedAt is null
                && string.IsNullOrEmpty(clip.TempPath) && string.IsNullOrEmpty(clip.ExportError);
            if (pristine) continue;
            clip.ExportStatus = ClipExportStatus.NotExported;
            clip.ExportError = null;
            clip.TempPath = null;
            clip.ExportedPath = null;
            clip.ExportedAt = null;
            clip.UpdatedAt = DateTimeOffset.Now;
            await _repo.UpdateClipAsync(clip, null, CancellationToken.None);
            resetAny = true;
        }
        if (resetAny) clips = (await _repo.GetClipsAsync(video.Id, CancellationToken.None)).OrderBy(c => c.Number).ToList();

        int exportedClips = 0;
        var toExport = clips.Where(c => c.ExportStatus != ClipExportStatus.Exported).ToList();
        if (toExport.Count > 0)
        {
            string stage = $"正在导出筛选片段（{toExport.Count} 个）";
            var clipProgress = new RelayProgress<ExportProgress>(p =>
            {
                double frac = needFull ? Math.Clamp(p.OverallFraction, 0, 1) * 0.5 : Math.Clamp(p.OverallFraction, 0, 1);
                report(stage, frac, p.FileName);
            });
            var batch = await _clipExporter.ExportBatchAsync(video, toExport, outDir, clipProgress, ct);
            exportedClips = batch.SuccessCount;
            if (batch.WasCancelled || ct.IsCancellationRequested)
            {
                await MarkNotExportedAsync(video, "已取消导出，可再次点击「确认处理」继续");
                return (VideoOutcome.Cancelled, exportedClips, 0, null);
            }
        }

        // 2) 以数据库为准复核片段产物
        clips = (await _repo.GetClipsAsync(video.Id, CancellationToken.None)).OrderBy(c => c.Number).ToList();
        var missingClips = clips.Where(c => !ClipInDirectory(c, outDir)).ToList();
        string? failReason = null;
        if (missingClips.Count > 0)
        {
            string firstErr = missingClips.Select(c => c.ExportError).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e)) ?? "";
            failReason = $"有 {missingClips.Count} 个筛选片段未成功导出" + (firstErr.Length > 0 ? "：" + firstErr : "");
        }

        // 3) 保留原片段：完整原视频只读复制到输出文件夹
        int exportedFull = 0;
        string? fullPath = null;
        if (failReason is null && needFull)
        {
            if (FullInDirectory(video, outDir))
            {
                fullPath = video.OutputFilePath;
            }
            else
            {
                string stage = "正在复制完整原视频";
                var fullProgress = new RelayProgress<ExportProgress>(p =>
                    report(stage, 0.5 + Math.Clamp(p.ClipFraction, 0, 1) * 0.5, p.FileName));
                var full = await _fullExporter.ExportFullAsync(video, outDir, fullProgress, ct);
                if (full.Cancelled || ct.IsCancellationRequested)
                {
                    await MarkNotExportedAsync(video, "已取消导出，可再次点击「确认处理」继续");
                    return (VideoOutcome.Cancelled, exportedClips, exportedFull, null);
                }
                if (!full.Success || string.IsNullOrWhiteSpace(full.OutputPath) || !File.Exists(full.OutputPath))
                {
                    failReason = full.Error ?? "完整保留原视频失败";
                }
                else
                {
                    fullPath = full.OutputPath;
                    exportedFull++;
                }
            }
        }

        // 4) 全部必要输出都落盘才记录「已导出」
        if (failReason is not null)
        {
            await MarkFailedAsync(video, failReason);
            return (VideoOutcome.Failed, exportedClips, exportedFull, failReason);
        }

        bool alreadyMarked = video.ExportedResultKind == video.ResultKind && video.ExportedAt.HasValue
            && (!needFull || string.Equals(video.OutputFilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        video.ExportedResultKind = video.ResultKind;
        video.ExportedAt = DateTimeOffset.Now;
        video.OutputFilePath = needFull
            ? fullPath
            : clips.OrderBy(c => c.Number).FirstOrDefault(c => c.ExportStatus == ClipExportStatus.Exported)?.ExportedPath;
        video.Status = VideoStatus.Completed;
        video.ErrorMessage = null;
        video.UpdatedAt = DateTimeOffset.Now;
        await _repo.UpdateVideoAsync(video, CancellationToken.None);
        return (alreadyMarked ? VideoOutcome.Skipped : VideoOutcome.Exported, exportedClips, exportedFull, null);
    }

    private static string BuildMessage(string outDir, bool cancelled, int exportedVideos, int failedVideos, int skippedVideos,
        int exportedClips, int exportedFull, IReadOnlyList<string> failures)
    {
        string head = cancelled ? "处理已取消" : (failedVideos > 0 ? "处理未全部成功" : "处理完成");
        var detail = new List<string>();
        if (exportedVideos > 0) detail.Add($"本次导出 {exportedVideos} 个视频");
        if (skippedVideos > 0) detail.Add($"{skippedVideos} 个视频的输出已在目标文件夹");
        if (exportedClips > 0) detail.Add($"片段 {exportedClips} 个");
        if (exportedFull > 0) detail.Add($"完整原视频 {exportedFull} 个");
        if (failedVideos > 0) detail.Add($"失败 {failedVideos} 个视频");
        if (detail.Count > 0) head += "：" + string.Join(" · ", detail);
        head += $"\n输出文件夹：{outDir}";
        if (failures.Count > 0)
            head += "\n" + string.Join("\n", failures.Take(5)) + (failures.Count > 5 ? $"\n… 另有 {failures.Count - 5} 条失败记录" : "");
        if (failedVideos > 0 || cancelled)
            head += "\n可再次点击「确认处理」重试，已成功导出的文件不会重复生成。";
        return head;
    }

    private async Task MarkFailedAsync(VideoItem video, string reason)
    {
        video.ExportedResultKind = VideoResultKind.None;
        video.ExportedAt = null;
        video.OutputFilePath = null;
        video.ErrorMessage = reason.Length > 600 ? reason[..600] + "…" : reason;
        video.UpdatedAt = DateTimeOffset.Now;
        await _repo.UpdateVideoAsync(video, CancellationToken.None);
    }

    private async Task MarkNotExportedAsync(VideoItem video, string message)
    {
        video.ExportedResultKind = VideoResultKind.None;
        video.ExportedAt = null;
        video.OutputFilePath = null;
        video.ErrorMessage = message;
        video.UpdatedAt = DateTimeOffset.Now;
        try { await _repo.UpdateVideoAsync(video, CancellationToken.None); } catch { /* 忽略 */ }
    }

    private static TaskExportSummary Fail(string message, string outDir, IReadOnlyList<string> failures) =>
        new(false, false, outDir, 0, 0, 0, 0, 0, failures) { Message = message };

    private static bool ClipInDirectory(ClipItem clip, string dir) =>
        clip.ExportStatus == ClipExportStatus.Exported &&
        !string.IsNullOrWhiteSpace(clip.ExportedPath) &&
        File.Exists(clip.ExportedPath) &&
        PathSafety.AreSameDirectory(Path.GetDirectoryName(clip.ExportedPath!), dir);

    private static bool FullInDirectory(VideoItem video, string dir) =>
        video.ExportedResultKind == VideoResultKind.FullSaved &&
        video.ResultKind == VideoResultKind.FullSaved &&
        !string.IsNullOrWhiteSpace(video.OutputFilePath) &&
        File.Exists(video.OutputFilePath) &&
        PathSafety.AreSameDirectory(Path.GetDirectoryName(video.OutputFilePath!), dir);
}

/// <summary>同步回调式 IProgress（不依赖同步上下文，避免进度回调乱序或丢到线程池）。</summary>
internal sealed class RelayProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public RelayProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
