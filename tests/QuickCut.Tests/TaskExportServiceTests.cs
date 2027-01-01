using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Media;
using Xunit;

namespace QuickCut.Tests;

/// <summary>两阶段流程：粗剪页只记录「保留 / 放弃」决定，首页「确认处理」统一导出到用户选择的文件夹。</summary>
public class TaskExportServiceTests
{
    [Fact]
    public async Task Decision_CanBeToggledRepeatedly_WithoutAnyFolderIo()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        string input = Path.Combine(ws.Root, "素材");
        Directory.CreateDirectory(input);
        string a = Path.Combine(input, "a.mp4");
        await File.WriteAllTextAsync(a, "raw");
        var local = new LocalTaskService(ws.Repo, ws.Scanner);
        var task = await local.EnsureTaskAsync(input, false);
        var sync = await local.SyncTaskAsync(task);
        var v = Assert.Single(sync.Videos);
        string expectedOut = Path.Combine(ws.Root, "素材_处理后");

        v.ResultKind = VideoResultKind.Trimmed;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);
        Assert.Equal("trimmed", (await ws.Repo.GetVideoAsync(v.Id))!.ResultKey);
        Assert.False(Directory.Exists(expectedOut));

        v.ResultKind = VideoResultKind.FullSaved;
        await ws.Repo.UpdateVideoAsync(v);
        Assert.Equal("full_saved", (await ws.Repo.GetVideoAsync(v.Id))!.ResultKey);
        Assert.False(Directory.Exists(expectedOut));

        v.ResultKind = VideoResultKind.Trimmed;
        await ws.Repo.UpdateVideoAsync(v);
        var reloaded = (await ws.Repo.GetVideoAsync(v.Id))!;
        Assert.True(reloaded.IsTrimFinished);
        Assert.True(reloaded.IsWaitingExport);
        Assert.False(reloaded.IsCompleted);
        Assert.Equal("未粗剪", reloaded.TrimStatusText); // 无剪出片段 → 未粗剪，与原片段决定独立
        Assert.Equal("原片段：放弃", reloaded.OriginalHandlingText);
        Assert.False(Directory.Exists(expectedOut));
        Assert.Equal("raw", await File.ReadAllTextAsync(a));
    }

    [Fact]
    public async Task ConfirmProcess_ExportsAllDecidedVideosToChosenFolder_AndKeepsOriginalUntouched()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var exporter = new TaskExportService(ws.Repo, ws.ExportService, new FullVideoExportService(ws.Analyzer, ws.Logger));
        string sourceDir = Path.Combine(ws.Root, "原片");
        string chosenOut = Path.Combine(ws.Root, "自选输出目录");
        Directory.CreateDirectory(sourceDir);
        string src1 = Path.Combine(sourceDir, "1_重庆旅游.mp4");
        string src2 = Path.Combine(sourceDir, "2_葛仙村.mp4");
        File.Copy(TestPaths.Media("1_重庆旅游.mp4"), src1);
        File.Copy(TestPaths.Media("2_葛仙村.mp4"), src2);
        var (v1, a1) = await ws.ImportVideoAsync(src1, 0);
        var (v2, a2) = await ws.ImportVideoAsync(src2, 1);
        await ws.AddClipAsync(v1, a1, 1, 1000, 3000);
        await ws.AddClipAsync(v2, a2, 1, 1000, 3000);

        v1.ResultKind = VideoResultKind.Trimmed;
        v2.ResultKind = VideoResultKind.FullSaved;
        v1.CompletedAt = v2.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v1);
        await ws.Repo.UpdateVideoAsync(v2);
        Assert.False(Directory.Exists(chosenOut));

        var videos = (await ws.Repo.GetVideosAsync()).ToList();
        var summary = await exporter.ExportAsync(videos, chosenOut);
        Assert.True(summary.Success, summary.Message);
        Assert.Equal(2, summary.VideosExported + summary.VideosSkipped);
        Assert.Equal(2, summary.ClipsExported);
        Assert.Equal(1, summary.FullVideosExported);

        var clips1 = await ws.Repo.GetClipsAsync(v1.Id);
        var clips2 = await ws.Repo.GetClipsAsync(v2.Id);
        Assert.Equal(chosenOut, Path.GetDirectoryName(clips1[0].ExportedPath));
        Assert.Equal(chosenOut, Path.GetDirectoryName(clips2[0].ExportedPath));
        Assert.True(File.Exists(clips1[0].ExportedPath));
        Assert.True(File.Exists(clips2[0].ExportedPath));

        var done1 = (await ws.Repo.GetVideoAsync(v1.Id))!;
        var done2 = (await ws.Repo.GetVideoAsync(v2.Id))!;
        Assert.True(done1.IsCompleted);
        Assert.True(done2.IsCompleted);
        Assert.Equal(VideoResultKind.Trimmed, done1.ExportedResultKind);
        Assert.Equal(VideoResultKind.FullSaved, done2.ExportedResultKind);
        Assert.Equal(chosenOut, Path.GetDirectoryName(done2.OutputFilePath));
        Assert.True(File.Exists(done2.OutputFilePath));

        // 原文件夹完全没动
        Assert.Equal(2, Directory.GetFiles(sourceDir).Length);
        Assert.Equal(new FileInfo(src1).Length, new FileInfo(src1).Length);
        Assert.True(File.Exists(src1) && File.Exists(src2));
        Assert.Empty(Directory.GetFiles(chosenOut, "*quickcut-tmp*"));
    }

    [Fact]
    public async Task ConfirmProcess_FailureKeepsDecision_AndRetrySucceeds()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var exporter = new TaskExportService(ws.Repo, ws.ExportService, new FullVideoExportService(ws.Analyzer, ws.Logger));
        string source = Path.Combine(ws.Root, "a.mp4");
        File.Copy(TestPaths.Media("1_重庆旅游.mp4"), source);
        var (v, analysis) = await ws.ImportVideoAsync(source);
        await ws.AddClipAsync(v, analysis, 1, 1000, 3000);
        v.ResultKind = VideoResultKind.Trimmed;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);

        // 输出路径被同名文件占用 → 失败后决定仍在，但没有完成标记
        string blocked = Path.Combine(ws.Root, "blocked");
        await File.WriteAllTextAsync(blocked, "blocker");
        var failed = await exporter.ExportAsync(new[] { v }, blocked);
        Assert.False(failed.Success);
        var afterFail = (await ws.Repo.GetVideoAsync(v.Id))!;
        Assert.Equal(VideoResultKind.Trimmed, afterFail.ResultKind);
        Assert.True(afterFail.IsTrimFinished);
        Assert.False(afterFail.IsCompleted);
        Assert.Equal(VideoResultKind.None, afterFail.ExportedResultKind);
        Assert.Equal("blocker", await File.ReadAllTextAsync(blocked));

        // 修复路径后再次点「确认处理」→ 成功且不重复生成
        File.Delete(blocked);
        string outDir = Path.Combine(ws.Root, "confirm_out");
        var ok = await exporter.ExportAsync(new[] { afterFail }, outDir);
        Assert.True(ok.Success, ok.Message);
        var done = (await ws.Repo.GetVideoAsync(v.Id))!;
        Assert.True(done.IsCompleted);
        Assert.Single(Directory.GetFiles(outDir));
    }
}
