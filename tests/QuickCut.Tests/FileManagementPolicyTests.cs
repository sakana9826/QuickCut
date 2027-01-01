using System.Security.Cryptography;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Media;
using Xunit;

namespace QuickCut.Tests;

/// <summary>文件管理原则：原文件夹只读、同级「原名_处理后」输出、trimmed / full_saved、重扫匹配与恢复。</summary>
public class FileManagementPolicyTests
{
    [Fact]
    public void ProcessedDirectory_IsSiblingWithSuffix_AndNeverEqualsOrInsideInput()
    {
        string root = Path.Combine(Path.GetTempPath(), "qc_policy_" + Guid.NewGuid().ToString("N")[..8]);
        string input = Path.Combine(root, "旅行素材");
        string output = PathSafety.BuildProcessedDirectory(input);
        Assert.Equal(Path.Combine(root, "旅行素材_处理后"), output);
        Assert.False(PathSafety.AreSameDirectory(input, output));
        Assert.False(PathSafety.IsSubdirectory(output, input));
        Assert.True(PathSafety.ValidateInputOutput(input, output).IsValid);
    }

    [Fact]
    public async Task Rescan_MatchesByPathAndFileInfo_PreservesTrimmedAndFullSaved()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);
        string input = Path.Combine(ws.Root, "原素材");
        Directory.CreateDirectory(input);
        string a = Path.Combine(input, "a.mp4");
        string b = Path.Combine(input, "b.mp4");
        await File.WriteAllTextAsync(a, "aaaa");
        await File.WriteAllTextAsync(b, "bbbb");
        var originalSnapshot = Directory.GetFiles(input).OrderBy(x => x).ToList();
        var mtimeA = File.GetLastWriteTimeUtc(a);
        var mtimeB = File.GetLastWriteTimeUtc(b);

        var task = await service.EnsureTaskAsync(input, recursive: false);
        Assert.Equal(Path.Combine(ws.Root, "原素材_处理后"), task.OutputDirectory);
        var sync = await service.SyncTaskAsync(task);
        Assert.Equal(2, sync.Videos.Count);
        var va = sync.Videos.Single(v => v.FileName == "a.mp4");
        var vb = sync.Videos.Single(v => v.FileName == "b.mp4");

        // a：完整保留 full_saved；b：粗剪 trimmed（产物文件真实存在）
        Directory.CreateDirectory(task.OutputDirectory);
        string fullOut = Path.Combine(task.OutputDirectory, "a.mp4");
        await File.WriteAllTextAsync(fullOut, "aaaa");
        va.Status = VideoStatus.Completed;
        va.ResultKind = VideoResultKind.FullSaved;
        va.ExportedResultKind = VideoResultKind.FullSaved;
        va.ExportedAt = DateTimeOffset.Now;
        va.OutputFilePath = fullOut;
        va.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(va);

        string clipOut = Path.Combine(task.OutputDirectory, "b_001.mp4");
        await File.WriteAllTextAsync(clipOut, "bbbb");
        vb.Status = VideoStatus.Completed;
        vb.ResultKind = VideoResultKind.Trimmed;
        vb.ExportedResultKind = VideoResultKind.Trimmed;
        vb.ExportedAt = DateTimeOffset.Now;
        vb.OutputFilePath = clipOut;
        vb.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(vb);
        var clip = new ClipItem
        {
            Id = "bclip", VideoId = vb.Id, Number = 1, StartMs = 0, EndMs = 1000,
            FileName = "b_001.mp4", ExportStatus = ClipExportStatus.Exported,
            ExportedPath = clipOut, ExportedAt = DateTimeOffset.Now
        };
        await ws.Repo.AddClipAsync(clip, Array.Empty<string>());

        // 重新扫描：按原路径 + 文件信息匹配，ID / 状态 / 结果标记 / 输出路径全部保留
        var rescan = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(task.Id) ?? task);
        Assert.Equal(0, rescan.AddedCount);
        Assert.Equal(0, rescan.RemovedCount);
        var ra = rescan.Videos.Single(v => v.Id == va.Id);
        var rb = rescan.Videos.Single(v => v.Id == vb.Id);
        Assert.Equal(VideoStatus.Completed, ra.Status);
        Assert.Equal(VideoResultKind.FullSaved, ra.ResultKind);
        Assert.Equal("full_saved", ra.ResultKey);
        Assert.Equal(fullOut, ra.OutputFilePath);
        Assert.Equal(VideoStatus.Completed, rb.Status);
        Assert.Equal(VideoResultKind.Trimmed, rb.ResultKind);
        Assert.Equal("trimmed", rb.ResultKey);
        Assert.Equal(clipOut, rb.OutputFilePath);
        Assert.Equal(ProjectTaskStatus.Completed, rescan.Task.Status);
        var clipsAfter = await ws.Repo.GetClipsAsync(vb.Id);
        Assert.Single(clipsAfter);
        Assert.Equal(ClipExportStatus.Exported, clipsAfter[0].ExportStatus);

        // 原始文件夹完全原样：文件列表、内容、修改时间都不变
        Assert.Equal(originalSnapshot, Directory.GetFiles(input).OrderBy(x => x).ToList());
        Assert.Equal("aaaa", await File.ReadAllTextAsync(a));
        Assert.Equal("bbbb", await File.ReadAllTextAsync(b));
        Assert.Equal(mtimeA, File.GetLastWriteTimeUtc(a));
        Assert.Equal(mtimeB, File.GetLastWriteTimeUtc(b));

        // 同一路径但文件信息变化（大小改变）→ 视为新文件，重置完成状态；原文件仍原地保留
        await File.WriteAllTextAsync(a, "aaaa-changed-size");
        var changed = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(task.Id) ?? task);
        var ca = changed.Videos.Single(v => v.Id == va.Id);
        Assert.Equal(VideoStatus.Pending, ca.Status);
        Assert.Equal(VideoResultKind.None, ca.ResultKind);
        Assert.Null(ca.CompletedAt);
        Assert.Null(ca.ExportedAt);
        Assert.Null(ca.OutputFilePath);
        Assert.False(ca.IsCompleted);
        Assert.Equal(ProjectTaskStatus.Paused, changed.Task.Status);
        Assert.True(File.Exists(a));
        Assert.Equal("aaaa-changed-size", await File.ReadAllTextAsync(a));
    }

    [Fact]
    public async Task Rescan_MissingOutputFile_InvalidatesCompletion_SoItCanBeRecovered()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);
        string input = Path.Combine(ws.Root, "素材B");
        Directory.CreateDirectory(input);
        string a = Path.Combine(input, "a.mp4");
        await File.WriteAllTextAsync(a, "data");
        var task = await service.EnsureTaskAsync(input, false);
        var sync = await service.SyncTaskAsync(task);
        var v = Assert.Single(sync.Videos);

        Directory.CreateDirectory(task.OutputDirectory);
        string fullOut = Path.Combine(task.OutputDirectory, "a.mp4");
        await File.WriteAllTextAsync(fullOut, "data");
        v.Status = VideoStatus.Completed;
        v.ResultKind = VideoResultKind.FullSaved;
        v.ExportedResultKind = VideoResultKind.FullSaved;
        v.ExportedAt = DateTimeOffset.Now;
        v.OutputFilePath = fullOut;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);

        File.Delete(fullOut);
        var rescan = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(task.Id) ?? task);
        var after = Assert.Single(rescan.Videos);
        Assert.Equal(VideoResultKind.FullSaved, after.ResultKind); // 粗剪决定保留
        Assert.Equal(VideoResultKind.None, after.ExportedResultKind); // 已导出结论失效
        Assert.Null(after.ExportedAt);
        Assert.False(after.IsCompleted);
        Assert.True(after.IsWaitingExport);
        Assert.True(rescan.Task.Status.IsPendingContinue());
        Assert.NotEqual(ProjectTaskStatus.Completed, rescan.Task.Status);
        Assert.True(File.Exists(a)); // 原始文件始终保留
    }

    [Fact]
    public async Task Rescan_DropOriginalWithoutClips_StaysCompleted_WithNoOutput()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);
        string input = Path.Combine(ws.Root, "素材D");
        Directory.CreateDirectory(input);
        string a = Path.Combine(input, "a.mp4");
        await File.WriteAllTextAsync(a, "data");
        var task = await service.EnsureTaskAsync(input, false);
        var sync = await service.SyncTaskAsync(task);
        var v = Assert.Single(sync.Videos);

        // 没有筛选片段时点「放弃」：原视频留在原文件夹，_处理后 为空，仍算粗剪完成（trimmed）
        Directory.CreateDirectory(task.OutputDirectory);
        v.Status = VideoStatus.Completed;
        v.ResultKind = VideoResultKind.Trimmed;
        v.ExportedResultKind = VideoResultKind.Trimmed;
        v.ExportedAt = DateTimeOffset.Now;
        v.OutputFilePath = null;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);
        Assert.Empty(Directory.GetFiles(task.OutputDirectory));

        var rescan = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(task.Id) ?? task);
        var after = Assert.Single(rescan.Videos);
        Assert.Equal(VideoStatus.Completed, after.Status);
        Assert.Equal(VideoResultKind.Trimmed, after.ResultKind);
        Assert.True(after.IsCompleted);
        Assert.True(after.IsTrimFinished);
        Assert.Equal("未粗剪", after.TrimStatusText); // 无剪出片段 → 未粗剪，与原片段决定独立
        Assert.Equal("原片段：放弃", after.OriginalHandlingText);
        Assert.Equal(ProjectTaskStatus.Completed, rescan.Task.Status);
        Assert.True(File.Exists(a));
        Assert.Empty(Directory.GetFiles(task.OutputDirectory));
    }

    [Fact]
    public async Task Rescan_FullSavedWithMissingClip_InvalidatesCompletion()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);
        string input = Path.Combine(ws.Root, "素材C");
        Directory.CreateDirectory(input);
        string a = Path.Combine(input, "a.mp4");
        await File.WriteAllTextAsync(a, "data");
        var task = await service.EnsureTaskAsync(input, false);
        var sync = await service.SyncTaskAsync(task);
        var v = Assert.Single(sync.Videos);

        // 保留原片段（full_saved）：完整原视频 + 1 个筛选片段都在「_处理后」
        Directory.CreateDirectory(task.OutputDirectory);
        string fullOut = Path.Combine(task.OutputDirectory, "a.mp4");
        string clipOut = Path.Combine(task.OutputDirectory, "a_风景_001.mp4");
        await File.WriteAllTextAsync(fullOut, "data");
        await File.WriteAllTextAsync(clipOut, "clip");
        v.Status = VideoStatus.Completed;
        v.ResultKind = VideoResultKind.FullSaved;
        v.ExportedResultKind = VideoResultKind.FullSaved;
        v.ExportedAt = DateTimeOffset.Now;
        v.OutputFilePath = fullOut;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);
        await ws.Repo.AddClipAsync(new ClipItem
        {
            Id = "c1", VideoId = v.Id, Number = 1, StartMs = 0, EndMs = 1000,
            FileName = "a_风景_001.mp4", ExportStatus = ClipExportStatus.Exported,
            ExportedPath = clipOut, ExportedAt = DateTimeOffset.Now
        }, Array.Empty<string>());

        // 筛选片段产物丢失 → 保留模式不再算完成，回退为未完成供重新导出；完整原视频与原始文件都不动
        File.Delete(clipOut);
        var rescan = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(task.Id) ?? task);
        var after = Assert.Single(rescan.Videos);
        Assert.Equal(VideoResultKind.FullSaved, after.ResultKind); // 决定保留
        Assert.Equal(VideoResultKind.None, after.ExportedResultKind);
        Assert.Null(after.ExportedAt);
        Assert.False(after.IsCompleted);
        Assert.True(after.IsWaitingExport);
        Assert.True(File.Exists(fullOut));
        Assert.True(File.Exists(a));
        var clipAfter = Assert.Single(await ws.Repo.GetClipsAsync(v.Id));
        Assert.Equal(ClipExportStatus.NotExported, clipAfter.ExportStatus);
    }

    [Fact]
    public async Task FullVideoExport_CopiesToProcessedFolder_KeepsOriginalUntouched_AndSupportsResume()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new FullVideoExportService(ws.Analyzer, ws.Logger);
        string input = Path.Combine(ws.Root, "旅行原片");
        Directory.CreateDirectory(input);
        string source = Path.Combine(input, "1_重庆旅游.mp4");
        File.Copy(TestPaths.Media("1_重庆旅游.mp4"), source);
        string outputDir = PathSafety.BuildProcessedDirectory(input);
        var video = new VideoItem
        {
            Id = "vfull", FilePath = source, FileName = Path.GetFileName(source),
            BaseName = Path.GetFileNameWithoutExtension(source), Extension = ".mp4"
        };

        string beforeHash = Sha256(source);
        var infoBefore = new FileInfo(source);
        var result = await service.ExportFullAsync(video, outputDir);
        Assert.True(result.Success, result.Error);
        Assert.True(File.Exists(result.OutputPath));
        Assert.Equal(Path.Combine(outputDir, "1_重庆旅游.mp4"), result.OutputPath);
        Assert.Equal(infoBefore.Length, new FileInfo(result.OutputPath).Length);
        Assert.Equal(beforeHash, Sha256(result.OutputPath));
        Assert.True(File.Exists(source));
        Assert.Equal(beforeHash, Sha256(source));
        Assert.Equal(infoBefore.Length, new FileInfo(source).Length);
        Assert.Equal(infoBefore.LastWriteTimeUtc, File.GetLastWriteTimeUtc(source));
        Assert.Empty(Directory.GetFiles(outputDir, "*quickcut-tmp*"));
        Assert.Single(Directory.GetFiles(input));

        // 断点恢复：已存在校验通过的完整文件时直接复用，不重复生成 _2
        var again = await service.ExportFullAsync(video, outputDir);
        Assert.True(again.Success, again.Error);
        Assert.Equal(result.OutputPath, again.OutputPath);
        Assert.Single(Directory.GetFiles(outputDir));
    }

    [Fact]
    public async Task FullVideoExport_RejectsSameFolder_AndLeavesScratchUntouched()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new FullVideoExportService(ws.Analyzer, ws.Logger);
        string input = Path.Combine(ws.Root, "原片2");
        Directory.CreateDirectory(input);
        string source = Path.Combine(input, "1_重庆旅游.mp4");
        File.Copy(TestPaths.Media("1_重庆旅游.mp4"), source);
        var video = new VideoItem { Id = "v2", FilePath = source, FileName = Path.GetFileName(source), Extension = ".mp4" };

        var sameDir = await service.ExportFullAsync(video, input);
        Assert.False(sameDir.Success);
        Assert.Single(Directory.GetFiles(input));

        var missing = await service.ExportFullAsync(new VideoItem { Id = "v3", FilePath = Path.Combine(input, "nothere.mp4") }, Path.Combine(ws.Root, "out"));
        Assert.False(missing.Success);
    }

    [Fact]
    public void TrimStatus_DependsOnClips_NotOnOriginalDecision()
    {
        var video = new VideoItem();
        Assert.Equal("未粗剪", video.TrimStatusText);
        Assert.False(video.HasCutClips);

        // 点了保留/放弃但没有剪出片段，依然是「未粗剪」
        video.ResultKind = VideoResultKind.FullSaved;
        Assert.True(video.IsTrimFinished);
        Assert.Equal("未粗剪", video.TrimStatusText);
        Assert.Equal("原片段：保留", video.OriginalHandlingText);

        // 剪出一个片段后即为「已粗剪」，与保留/放弃决定无关
        video.ClipCount = 1;
        Assert.True(video.HasCutClips);
        Assert.Equal("已粗剪", video.TrimStatusText);
        video.ResultKind = VideoResultKind.Trimmed;
        Assert.Equal("已粗剪", video.TrimStatusText);
        Assert.Equal("原片段：放弃", video.OriginalHandlingText);
    }

    [Fact]
    public void AutoInOut_DefaultsToStartAndEnd_WhenNeverMarked()
    {
        // 先按 O：入点自动放在最前面（0）
        Assert.Equal(0L, ClipRangeValidator.ResolveAutoInPoint(null, 6000));
        Assert.True(ClipRangeValidator.Validate(ClipRangeValidator.ResolveAutoInPoint(null, 6000), 6000, 30000).IsValid);
        Assert.Null(ClipRangeValidator.ResolveAutoInPoint(null, 0));
        Assert.Equal(3000L, ClipRangeValidator.ResolveAutoInPoint(3000, 6000));

        // 先按 I：出点自动放在最后（总时长）
        Assert.Equal(30000L, ClipRangeValidator.ResolveAutoOutPoint(null, 4000, 30000));
        Assert.True(ClipRangeValidator.Validate(4000, ClipRangeValidator.ResolveAutoOutPoint(null, 4000, 30000), 30000).IsValid);
        Assert.Null(ClipRangeValidator.ResolveAutoOutPoint(null, 30000, 30000));
        Assert.Equal(9000L, ClipRangeValidator.ResolveAutoOutPoint(9000, 4000, 30000));
    }

    [Fact]
    public void CookieBrowsers_QuickCutChrome_ResolvesToIsolatedProfile()
    {
        Assert.Equal(CookieBrowsers.QuickCutChrome, CookieBrowsers.Normalize("quickcut-chrome"));
        var spec = CookieBrowsers.ResolveYtDlpSpec(CookieBrowsers.QuickCutChrome);
        Assert.StartsWith("chrome:", spec);
        Assert.EndsWith(Path.Combine("BrowserCookieProfile", "Default"), spec);
        Assert.Equal("chrome", CookieBrowsers.ResolveYtDlpSpec("chrome"));
        Assert.Equal("", CookieBrowsers.ResolveYtDlpSpec(""));
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }
}
