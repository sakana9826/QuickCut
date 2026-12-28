using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Media;

namespace QuickCut.Tests;

public class ExportServiceTests
{
    [Fact]
    public void FfmpegArguments_ArePureStreamCopy_NoReencode()
    {
        var info = new MediaInfo { FilePath = @"D:\in\a.mp4", VideoCodec = "h264", AudioCodec = "aac", AudioStreams = 1 };
        var plan = KeyframeExportPlanner.Plan(1000, 5000, new long[] { 0, 2000, 4000, 6000 }, 12000);
        var args = ClipExportService.BuildFfmpegArguments(info, plan, 151, @"D:\out\x.quickcut-tmp-1.mp4").ToList();
        var joined = string.Join(" ", args);

        Assert.Contains("-c copy", joined);
        Assert.Contains("-ss 0.000", joined);
        Assert.Contains("-frames:v 151", joined);
        Assert.Contains("-shortest", joined);
        Assert.Contains("-map 0:v:0", joined);
        Assert.Contains("-map 0:a:0?", joined);
        Assert.Contains("-movflags +faststart", joined);
        Assert.DoesNotContain("-t ", joined);
        Assert.DoesNotContain("-c:v", joined);
        Assert.DoesNotContain("-c:a", joined);
        Assert.DoesNotContain("libx264", joined);
        Assert.DoesNotContain("libx265", joined);
        Assert.DoesNotContain("preset", joined);
        Assert.DoesNotContain("-avoid_negative_ts", joined);

        var mkvArgs = ClipExportService.BuildFfmpegArguments(info, plan, 151, @"D:\out\x.mkv");
        Assert.DoesNotContain("-movflags", string.Join(" ", mkvArgs));
    }

    [Fact]
    public async Task Export_H264_ExactKeyframeRange_ProducesVerifiedFile()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var clip = await ws.AddClipAsync(video, analysis, 1, 2000, 4000, "Aload", "风景");
        Assert.False(clip.IsKeyframeSnapped);
        Assert.Equal(2000, clip.ActualStartMs);
        Assert.Equal(4000, clip.ActualEndMs);

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(0, result.FailedCount);
        Assert.Equal(0, result.CancelledCount);

        var expectedPath = Path.Combine(ws.OutputDir, "1_重庆旅游_Aload_风景_001.mp4");
        Assert.True(File.Exists(expectedPath));
        Assert.Empty(Directory.GetFiles(ws.OutputDir, "*quickcut-tmp*"));

        var output = await ws.Analyzer.ProbeAsync(expectedPath);
        Assert.Equal("h264", output.VideoCodec);
        Assert.Equal("aac", output.AudioCodec);
        Assert.True(output.HasAudio);
        Assert.Equal(1280, output.Width);
        Assert.Equal(720, output.Height);
        Assert.InRange(output.DurationMs, 1750, 2250);

        var persisted = await ws.Repo.GetClipAsync(clip.Id);
        Assert.NotNull(persisted);
        Assert.Equal(ClipExportStatus.Exported, persisted!.ExportStatus);
        Assert.Equal(expectedPath, persisted.ExportedPath);
        Assert.Null(persisted.TempPath);
        Assert.Null(persisted.ExportError);
        Assert.NotNull(persisted.ExportedAt);
    }

    [Fact]
    public async Task Export_NonKeyframeRange_SnapsOutwardAndReportsActualRange()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var clip = await ws.AddClipAsync(video, analysis, 1, 1200, 5200, "Aload");
        Assert.True(clip.IsKeyframeSnapped);
        Assert.Equal(0, clip.ActualStartMs);
        Assert.Equal(6000, clip.ActualEndMs);

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);
        var output = await ws.Analyzer.ProbeAsync(Path.Combine(ws.OutputDir, clip.FileName));
        Assert.InRange(output.DurationMs, 5600, 6400);
        var persisted = (await ws.Repo.GetClipAsync(clip.Id))!;
        Assert.Equal(0, persisted.ActualStartMs);
        Assert.Equal(6000, persisted.ActualEndMs);
    }

    [Theory]
    [InlineData("2_葛仙村.mp4", "hevc", true)]
    [InlineData("3_山城步道.mov", "h264", true)]
    [InlineData("10_夜景素材.mkv", "h264", true)]
    [InlineData("4_无音轨.mp4", "h264", false)]
    public async Task Export_OtherContainersAndCodecs_PreserveCodecsAndExtension(string fileName, string expectedVideoCodec, bool expectAudio)
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media(fileName));
        var clip = await ws.AddClipAsync(video, analysis, 1, 2500, 5500, "Bload", "室外");
        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);

        var finalName = clip.FileName;
        Assert.EndsWith(Path.GetExtension(fileName), finalName);
        Assert.Contains("_001", finalName);
        var outputPath = Path.Combine(ws.OutputDir, finalName);
        Assert.True(File.Exists(outputPath));

        var output = await ws.Analyzer.ProbeAsync(outputPath);
        Assert.Equal(expectedVideoCodec, output.VideoCodec);
        Assert.Equal(expectAudio, output.HasAudio);
        Assert.Equal(expectAudio, output.AudioCodec == analysis.Info.AudioCodec && expectAudio);
        Assert.Equal(video.Width, output.Width);
        Assert.Equal(video.Height, output.Height);
        var expectedMs = clip.ActualEndMs - clip.ActualStartMs;
        long tolerance = Math.Clamp((long)(expectedMs * 0.08), 350, 900);
        Assert.InRange(output.DurationMs, expectedMs - tolerance, expectedMs + tolerance);
        Assert.Empty(Directory.GetFiles(ws.OutputDir, "*quickcut-tmp*"));
    }

    [Fact]
    public async Task Export_VfrClip_UsesRealKeyframesNotFixedFpsAssumption()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("5_变帧率.mp4"));
        Assert.True(video.IsVfr);
        var keys = analysis.KeyframesMs;
        Assert.True(keys.Count > 2);

        var clip = await ws.AddClipAsync(video, analysis, 1, 3000, 10000, "Bload");
        Assert.Contains(clip.ActualStartMs, keys);
        Assert.Contains(clip.ActualEndMs, keys);
        Assert.True(clip.ActualStartMs <= 3000);
        Assert.True(clip.ActualEndMs >= 10000);

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);

        var output = await ws.Analyzer.ProbeAsync(Path.Combine(ws.OutputDir, clip.FileName));
        Assert.Equal("h264", output.VideoCodec);
        Assert.Equal("aac", output.AudioCodec);
        var expectedMs = clip.ActualEndMs - clip.ActualStartMs;
        long tolerance = Math.Clamp((long)(expectedMs * 0.06), 350, 900);
        Assert.InRange(output.DurationMs, expectedMs - tolerance, expectedMs + tolerance);
        Assert.True(output.IsVfr, "VFR 源经流复制后应保持变帧率特征");
    }

    [Fact]
    public async Task Export_MultipleClips_ExecutesInOrderAndKeepsIndependentNumbers()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var c1 = await ws.AddClipAsync(video, analysis, 1, 0, 2000, "Aload", "风景");
        var c2 = await ws.AddClipAsync(video, analysis, 2, 2000, 4000, "Bload", "室外");
        var c3 = await ws.AddClipAsync(video, analysis, 3, 4000, 7000, "美食");

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { c1, c2, c3 }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);
        Assert.Equal(3, result.SuccessCount);
        Assert.Equal(new[] { 1, 2, 3 }, result.Items.Select(i => i.ClipNumber).ToArray());

        var names = new[]
        {
            "1_重庆旅游_Aload_风景_001.mp4",
            "1_重庆旅游_Bload_室外_002.mp4",
            "1_重庆旅游_美食_003.mp4"
        };
        foreach (var n in names)
        {
            var path = Path.Combine(ws.OutputDir, n);
            Assert.True(File.Exists(path), "缺少输出文件 " + n);
            var info = await ws.Analyzer.ProbeAsync(path);
            Assert.Equal("h264", info.VideoCodec);
        }

        var clips = await ws.Repo.GetClipsAsync(video.Id);
        Assert.All(clips, c => Assert.Equal(ClipExportStatus.Exported, c.ExportStatus));
    }

    [Fact]
    public async Task Export_OverlappingClips_AreAllowedAndBothSucceed()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var c1 = await ws.AddClipAsync(video, analysis, 1, 0, 4000, "Aload");
        var c2 = await ws.AddClipAsync(video, analysis, 2, 2000, 6000, "Bload");
        Assert.True(KeyframeExportPlanner.RangesOverlap(c1.ActualStartMs, c1.ActualEndMs, c2.ActualStartMs, c2.ActualEndMs));

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { c1, c2 }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);
        Assert.Equal(2, result.SuccessCount);
        Assert.True(File.Exists(Path.Combine(ws.OutputDir, c1.FileName)));
        Assert.True(File.Exists(Path.Combine(ws.OutputDir, c2.FileName)));
    }

    [Fact]
    public async Task Export_FileNameCollision_AppendsSuffixAndNeverOverwrites()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        Directory.CreateDirectory(ws.OutputDir);
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var clip = await ws.AddClipAsync(video, analysis, 1, 2000, 4000, "Aload");

        // 片段创建之后，外部进程占用了目标文件名
        var occupiedPath = Path.Combine(ws.OutputDir, clip.FileName);
        await File.WriteAllTextAsync(occupiedPath, "EXISTING-FILE-DO-NOT-TOUCH");

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.True(result.AllSucceeded, result.BatchError);
        var item = Assert.Single(result.Items);
        Assert.True(item.FileNameAdjusted);
        Assert.Equal("1_重庆旅游_Aload_001_2.mp4", item.FinalFileName);
        Assert.Equal("EXISTING-FILE-DO-NOT-TOUCH", await File.ReadAllTextAsync(occupiedPath));
        Assert.True(File.Exists(Path.Combine(ws.OutputDir, item.FinalFileName)));

        var persisted = (await ws.Repo.GetClipAsync(clip.Id))!;
        Assert.Equal(item.FinalFileName, persisted.FileName);
        Assert.Equal(ClipExportStatus.Exported, persisted.ExportStatus);
    }

    [Fact]
    public async Task Export_FailureDoesNotBlockFollowingClips_AndKeepsSuccessfulOnes()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        // 使用工作区内的副本，便于模拟“导出中途源文件消失”
        var source = Path.Combine(ws.Root, "长视频.mp4");
        var backup = Path.Combine(ws.Root, "长视频.backup");
        File.Copy(TestPaths.LongMedia("6_长视频.mp4"), source);
        File.Copy(source, backup);

        var (video, analysis) = await ws.ImportVideoAsync(source);
        var c1 = await ws.AddClipAsync(video, analysis, 1, 20000, 22000, "Aload");
        var c2 = await ws.AddClipAsync(video, analysis, 2, 22000, 24000, "Bload");
        var c3 = await ws.AddClipAsync(video, analysis, 3, 24000, 26000, "风景");

        var progress = new InlineProgress<ExportProgress>(p =>
        {
            if (p.Status == ClipExportStatus.Exported && p.ClipNumber == 1)
            {
                // 第一个片段成功后，模拟外部原因使源文件暂时不可用
                if (File.Exists(source)) File.Delete(source);
            }
            else if (p.Status == ClipExportStatus.Failed && p.ClipNumber == 2)
            {
                // 第二个片段失败后源文件恢复，第三个片段应能继续成功
                if (!File.Exists(source)) File.Copy(backup, source);
            }
        });

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { c1, c2, c3 }, ws.OutputDir, progress);
        Assert.False(result.AllSucceeded);
        Assert.Equal(2, result.SuccessCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal(0, result.CancelledCount);
        Assert.Equal(3, result.Items.Count);
        Assert.True(result.Items[0].Success);
        Assert.False(result.Items[1].Success);
        Assert.NotNull(result.Items[1].Error);
        Assert.True(result.Items[2].Success);

        Assert.True(File.Exists(Path.Combine(ws.OutputDir, c1.FileName)));
        Assert.False(File.Exists(Path.Combine(ws.OutputDir, c2.FileName)));
        Assert.True(File.Exists(Path.Combine(ws.OutputDir, c3.FileName)));
        Assert.Empty(Directory.GetFiles(ws.OutputDir, "*quickcut-tmp*"));

        var persisted = await ws.Repo.GetClipsAsync(video.Id);
        Assert.Equal(ClipExportStatus.Exported, persisted[0].ExportStatus);
        Assert.Equal(ClipExportStatus.Failed, persisted[1].ExportStatus);
        Assert.NotNull(persisted[1].ExportError);
        Assert.Equal(ClipExportStatus.Exported, persisted[2].ExportStatus);
    }

    [Fact]
    public async Task Export_Cancel_StopsCurrentAndCancelsUnstartedTasks_CleansTempFiles()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.LongMedia("6_长视频.mp4"));
        var clips = new List<ClipItem>();
        for (int i = 0; i < 5; i++)
            clips.Add(await ws.AddClipAsync(video, analysis, i + 1, 20000 + i * 10000, 40000 + i * 10000, i % 2 == 0 ? "Aload" : "Bload"));

        using var cts = new CancellationTokenSource();
        var progress = new InlineProgress<ExportProgress>(p =>
        {
            if (p.Status == ClipExportStatus.Exporting && p.ClipNumber == 2 && p.Message.StartsWith("正在导出"))
                cts.Cancel();
        });

        var result = await ws.ExportService.ExportBatchAsync(video, clips, ws.OutputDir, progress, cts.Token);
        Assert.True(result.WasCancelled);
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(4, result.CancelledCount);
        Assert.Equal(0, result.FailedCount);
        Assert.True(result.Items[0].Success);
        Assert.All(result.Items.Skip(1), i => Assert.True(i.Cancelled));

        Assert.True(File.Exists(Path.Combine(ws.OutputDir, clips[0].FileName)));
        for (int i = 1; i < clips.Count; i++)
            Assert.False(File.Exists(Path.Combine(ws.OutputDir, clips[i].FileName)), $"不应生成未完成文件 {clips[i].FileName}");
        Assert.Empty(Directory.GetFiles(ws.OutputDir, "*quickcut-tmp*"));

        var persisted = await ws.Repo.GetClipsAsync(video.Id);
        Assert.Equal(ClipExportStatus.Exported, persisted[0].ExportStatus);
        Assert.All(persisted.Skip(1), c => Assert.Equal(ClipExportStatus.Cancelled, c.ExportStatus));
    }

    [Fact]
    public async Task Export_OutputPathIsAFile_FailsAllClipsWithClearReason()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var c1 = await ws.AddClipAsync(video, analysis, 1, 0, 2000, "Aload");
        var c2 = await ws.AddClipAsync(video, analysis, 2, 2000, 4000, "Bload");

        var badOutput = Path.Combine(ws.Root, "not-a-directory");
        await File.WriteAllTextAsync(badOutput, "file-blocking-output-directory");

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { c1, c2 }, badOutput);
        Assert.False(result.AllSucceeded);
        Assert.NotNull(result.BatchError);
        Assert.Equal(2, result.FailedCount);
        Assert.Equal(0, result.SuccessCount);
        Assert.Equal("file-blocking-output-directory", await File.ReadAllTextAsync(badOutput));

        var persisted = await ws.Repo.GetClipsAsync(video.Id);
        Assert.All(persisted, c =>
        {
            Assert.Equal(ClipExportStatus.Failed, c.ExportStatus);
            Assert.False(string.IsNullOrWhiteSpace(c.ExportError));
            Assert.Null(c.ExportedPath);
        });
    }

    [Fact]
    public async Task Export_MissingSource_FailsWithoutCreatingFakeOutput()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var source = Path.Combine(ws.Root, "临时源.mp4");
        File.Copy(TestPaths.Media("1_重庆旅游.mp4"), source);
        var (video, analysis) = await ws.ImportVideoAsync(source);
        var clip = await ws.AddClipAsync(video, analysis, 1, 0, 2000, "Aload");
        File.Delete(source);

        var result = await ws.ExportService.ExportBatchAsync(video, new[] { clip }, ws.OutputDir);
        Assert.False(result.AllSucceeded);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains("无法读取源视频", result.BatchError);
        Assert.False(Directory.Exists(ws.OutputDir) && Directory.GetFiles(ws.OutputDir).Length > 0);
        var persisted = (await ws.Repo.GetClipAsync(clip.Id))!;
        Assert.Equal(ClipExportStatus.Failed, persisted.ExportStatus);
        Assert.Null(persisted.ExportedPath);
    }

    [Fact]
    public async Task Export_AlreadyExportedClips_AreSkippedAndNotOverwritten()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var c1 = await ws.AddClipAsync(video, analysis, 1, 0, 2000, "Aload");
        var c2 = await ws.AddClipAsync(video, analysis, 2, 2000, 4000, "Bload");

        var first = await ws.ExportService.ExportBatchAsync(video, new[] { c1 }, ws.OutputDir);
        Assert.True(first.AllSucceeded);
        var firstPath = Path.Combine(ws.OutputDir, c1.FileName);
        var firstWriteTime = File.GetLastWriteTimeUtc(firstPath);
        var firstLength = new FileInfo(firstPath).Length;

        var refreshedC1 = (await ws.Repo.GetClipAsync(c1.Id))!;
        var refreshedC2 = (await ws.Repo.GetClipAsync(c2.Id))!;
        var second = await ws.ExportService.ExportBatchAsync(video, new[] { refreshedC1, refreshedC2 }, ws.OutputDir);
        Assert.True(second.AllSucceeded, second.BatchError);
        Assert.Equal(1, second.AlreadyExportedCount);
        Assert.Equal(1, second.SuccessCount);
        Assert.Equal(firstWriteTime, File.GetLastWriteTimeUtc(firstPath));
        Assert.Equal(firstLength, new FileInfo(firstPath).Length);
        Assert.True(File.Exists(Path.Combine(ws.OutputDir, c2.FileName)));
    }

    [Theory]
    [InlineData("av_interleaved_write_frame(): No space left on device", true)]
    [InlineData("Error writing trailer: There is not enough space on the disk", true)]
    [InlineData("muxer: Disk full", true)]
    [InlineData("write error: ENOSPC", true)]
    [InlineData("Invalid data found when processing input", false)]
    [InlineData("", false)]
    public void DiskFull_IsClassifiedForFriendlyReason(string stderr, bool expected)
    {
        Assert.Equal(expected, ClipExportService.IsDiskFull(stderr));
        var summary = ClipExportService.SummarizeStderr(stderr);
        Assert.False(string.IsNullOrWhiteSpace(summary));
    }
}
