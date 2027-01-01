using Microsoft.Data.Sqlite;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Data;

namespace QuickCut.Tests;

public class PersistenceTests
{
    [Fact]
    public async Task DefaultTags_AreSeededInExpectedOrder()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var tags = await ws.Repo.GetTagsAsync();
        Assert.Equal(new[] { "Aload", "Bload", "风景", "室内", "室外", "夜景", "白天", "活动", "美食", "人物", "其他" }, tags.Select(t => t.Name).ToArray());
        Assert.All(tags, t => Assert.True(t.IncludeInFileName));
        Assert.Equal(Enumerable.Range(0, 11), tags.Select(t => t.SortOrder));

        // 再次 Initialize 不重复写入默认标签
        var repo2 = new QuickCutRepository(ws.Paths.DatabasePath);
        await repo2.InitializeAsync();
        Assert.Equal(11, (await repo2.GetTagsAsync()).Count);
    }

    [Fact]
    public async Task Tags_Crud_Color_Order_IncludeFlag_AndPresets()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var tags = (await ws.Repo.GetTagsAsync()).ToList();

        // 新增
        var custom = new TagDefinition { Name = "航拍", ColorHex = "#22D3EE", SortOrder = tags.Count, IncludeInFileName = true };
        await ws.Repo.AddTagAsync(custom);
        tags.Add(custom);
        Assert.Contains(await ws.Repo.GetTagsAsync(), t => t.Name == "航拍" && t.ColorHex == "#22D3EE");

        // 重名（不区分大小写）被数据库拒绝
        await Assert.ThrowsAsync<SqliteException>(() => ws.Repo.AddTagAsync(new TagDefinition { Name = "aload" }));

        // 改名、改色、关闭参与命名
        custom.Name = "航拍镜头";
        custom.ColorHex = "#F97316";
        custom.IncludeInFileName = false;
        await ws.Repo.UpdateTagAsync(custom);
        var reloaded = (await ws.Repo.GetTagsAsync()).Single(t => t.Id == custom.Id);
        Assert.Equal("航拍镜头", reloaded.Name);
        Assert.Equal("#F97316", reloaded.ColorHex);
        Assert.False(reloaded.IncludeInFileName);

        // 排序：把新标签移到最前
        tags.Remove(custom);
        tags.Insert(0, custom);
        await ws.Repo.SaveTagOrderAsync(tags);
        var ordered = await ws.Repo.GetTagsAsync();
        Assert.Equal("航拍镜头", ordered[0].Name);
        Assert.Equal("Aload", ordered[1].Name);

        // 预设：新增 / 更新 / 读取
        var preset = new TagPreset { Name = "旅行快剪", TagIds = new List<string> { ordered[1].Id, ordered[2].Id }, SortOrder = 0 };
        await ws.Repo.SavePresetAsync(preset);
        var presets = await ws.Repo.GetPresetsAsync();
        var saved = Assert.Single(presets);
        Assert.Equal("旅行快剪", saved.Name);
        Assert.Equal(preset.TagIds, saved.TagIds);
        Assert.Throws<SqliteException>(() => ws.Repo.SavePresetAsync(new TagPreset { Name = "旅行快剪" }).GetAwaiter().GetResult());

        saved.TagIds = new List<string> { ordered[1].Id };
        saved.Name = "旅行快剪 v2";
        await ws.Repo.SavePresetAsync(saved);
        var updated = Assert.Single(await ws.Repo.GetPresetsAsync());
        Assert.Equal("旅行快剪 v2", updated.Name);
        Assert.Single(updated.TagIds);

        // 删除
        await ws.Repo.DeletePresetAsync(saved.Id);
        Assert.Empty(await ws.Repo.GetPresetsAsync());
        await ws.Repo.DeleteTagAsync(custom.Id);
        Assert.DoesNotContain(await ws.Repo.GetTagsAsync(), t => t.Id == custom.Id);
    }

    [Fact]
    public async Task Project_Video_Clips_AndSettings_RoundTripAcrossReopen()
    {
        string dbPath;
        string inputDir, outputDir;
        string videoId, clipId, exportedClipId, tagId1, tagId2;
        await using (var ws = await TestWorkspace.CreateAsync())
        {
            dbPath = ws.Paths.DatabasePath;
            inputDir = Path.Combine(ws.Root, "in");
            outputDir = Path.Combine(ws.Root, "out");
            await ws.Repo.UpdateProjectFoldersAsync(inputDir, outputDir);
            var tags = await ws.Repo.GetTagsAsync();
            tagId1 = tags.Single(t => t.Name == "Bload").Id;
            tagId2 = tags.Single(t => t.Name == "美食").Id;

            var video = new VideoItem
            {
                FilePath = Path.Combine(inputDir, "重庆旅游.mp4"),
                FileName = "重庆旅游.mp4",
                BaseName = "重庆旅游",
                Extension = ".mp4",
                SortIndex = 0,
                DurationMs = 123456,
                VideoCodec = "hevc",
                AudioCodec = "aac",
                Width = 3840,
                Height = 2160,
                AvgFps = 23.976,
                NominalFps = 24,
                IsVfr = true,
                FileSizeBytes = 999999,
                Status = VideoStatus.InProgress,
                PlaybackPositionMs = 43210,
                InPointMs = 12000,
                OutPointMs = 18000,
                NextClipNumber = 4,
                ErrorMessage = null
            };
            await ws.Repo.AddVideoAsync(video);
            videoId = video.Id;
            await ws.Repo.SetCurrentVideoAsync(videoId);

            var clip = new ClipItem
            {
                VideoId = videoId, Number = 1, StartMs = 12000, EndMs = 18000, ActualStartMs = 10000, ActualEndMs = 20000,
                FileName = "重庆旅游_Bload_美食_001.mp4", ExportStatus = ClipExportStatus.NotExported
            };
            await ws.Repo.AddClipAsync(clip, new[] { tagId1, tagId2 });
            clipId = clip.Id;

            var exported = new ClipItem
            {
                VideoId = videoId, Number = 3, StartMs = 30000, EndMs = 40000, ActualStartMs = 30000, ActualEndMs = 40000,
                FileName = "重庆旅游_Bload_003.mp4", ExportStatus = ClipExportStatus.Exported,
                ExportedPath = Path.Combine(outputDir, "重庆旅游_Bload_003.mp4"),
                ExportedAt = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.FromHours(8))
            };
            await ws.Repo.AddClipAsync(exported, new[] { tagId1 });
            exportedClipId = exported.Id;

            var settings = new AppSettings
            {
                DefaultInputDirectory = inputDir, DefaultOutputDirectory = outputDir,
                RecursiveScan = true, DefaultPlaybackSpeed = 1.5, AutoSave = false, Theme = ThemeNames.Midnight,
                FfmpegPath = @"C:\ffmpeg\bin\ffmpeg.exe", FfprobePath = @"C:\ffmpeg\bin\ffprobe.exe",
                LastSelectedTagIds = new List<string> { tagId1, tagId2 }
            };
            await new SettingsService(ws.Repo).SaveAsync(settings);
        }

        // 模拟应用重启：全新仓储实例打开同一个 SQLite 文件
        var repo = new QuickCutRepository(dbPath);
        await repo.InitializeAsync();
        var project = await repo.GetProjectAsync();
        Assert.True(PathSafety.AreSameDirectory(inputDir, project.InputDirectory));
        Assert.True(PathSafety.AreSameDirectory(outputDir, project.OutputDirectory));
        Assert.Equal(videoId, project.CurrentVideoId);

        var videos = await repo.GetVideosAsync();
        var v = Assert.Single(videos);
        Assert.Equal("重庆旅游.mp4", v.FileName);
        Assert.Equal("hevc", v.VideoCodec);
        Assert.Equal(3840, v.Width);
        Assert.True(v.IsVfr);
        Assert.Equal(43210, v.PlaybackPositionMs);
        Assert.Equal(12000, v.InPointMs);
        Assert.Equal(18000, v.OutPointMs);
        Assert.Equal(4, v.NextClipNumber);
        Assert.Equal(VideoStatus.InProgress, v.Status);

        var clips = await repo.GetClipsAsync(videoId);
        Assert.Equal(new[] { 1, 3 }, clips.Select(c => c.Number).ToArray());
        var c1 = clips[0];
        Assert.Equal(10000, c1.ActualStartMs);
        Assert.Equal(20000, c1.ActualEndMs);
        Assert.Equal(new[] { "Bload", "美食" }, c1.Tags.Select(t => t.Name).ToArray());
        Assert.Equal(ClipExportStatus.NotExported, c1.ExportStatus);

        var c3 = clips[1];
        Assert.Equal(ClipExportStatus.Exported, c3.ExportStatus);
        Assert.Equal(Path.Combine(outputDir, "重庆旅游_Bload_003.mp4"), c3.ExportedPath);
        Assert.NotNull(c3.ExportedAt);

        var settingsBack = await new SettingsService(repo).LoadAsync();
        Assert.True(settingsBack.RecursiveScan);
        Assert.Equal(1.5, settingsBack.DefaultPlaybackSpeed);
        Assert.False(settingsBack.AutoSave);
        Assert.Equal(ThemeNames.Midnight, settingsBack.Theme);
        Assert.Equal(@"C:\ffmpeg\bin\ffmpeg.exe", settingsBack.FfmpegPath);
        Assert.Equal(2, settingsBack.LastSelectedTagIds.Count);
    }

    [Fact]
    public async Task Recovery_MarksInterruptedExportAsFailed_NeverAsSuccess()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var (video, analysis) = await ws.ImportVideoAsync(TestPaths.Media("1_重庆旅游.mp4"));
        var done = await ws.AddClipAsync(video, analysis, 1, 0, 2000, "Aload");
        var interrupted = await ws.AddClipAsync(video, analysis, 2, 2000, 4000, "Bload");
        var failed = await ws.AddClipAsync(video, analysis, 3, 4000, 6000, "风景");

        // 模拟上次运行中的持久化状态
        var c1 = (await ws.Repo.GetClipAsync(done.Id))!;
        c1.ExportStatus = ClipExportStatus.Exported;
        var exportedPath = Path.Combine(ws.OutputDir, c1.FileName);
        Directory.CreateDirectory(ws.OutputDir);
        await File.WriteAllTextAsync(exportedPath, "done");
        c1.ExportedPath = exportedPath;
        c1.ExportedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateClipAsync(c1);

        var c2 = (await ws.Repo.GetClipAsync(interrupted.Id))!;
        c2.ExportStatus = ClipExportStatus.Exporting;
        c2.TempPath = Path.Combine(ws.OutputDir, "x.quickcut-tmp-dead.mp4");
        await ws.Repo.UpdateClipAsync(c2);

        var c3 = (await ws.Repo.GetClipAsync(failed.Id))!;
        c3.ExportStatus = ClipExportStatus.Failed;
        c3.ExportError = "原失败原因";
        await ws.Repo.UpdateClipAsync(c3);

        // 模拟重启恢复
        var repo2 = new QuickCutRepository(ws.Paths.DatabasePath);
        await repo2.InitializeAsync();
        var recovered = await repo2.RecoverInterruptedExportsAsync(DateTimeOffset.Now, "上次导出被中断（应用意外退出），请重新导出。");
        var item = Assert.Single(recovered);
        Assert.Equal(interrupted.Id, item.Id);
        Assert.Equal(ClipExportStatus.Failed, item.ExportStatus);
        Assert.Contains("中断", item.ExportError);

        var after = await repo2.GetClipsAsync(video.Id);
        Assert.Equal(ClipExportStatus.Exported, after[0].ExportStatus);
        Assert.Equal(ClipExportStatus.Failed, after[1].ExportStatus);
        Assert.Contains("中断", after[1].ExportError);
        Assert.Null(after[1].ExportedPath);
        Assert.Null(after[1].ExportedAt);
        Assert.Equal(ClipExportStatus.Failed, after[2].ExportStatus);
        Assert.Equal("原失败原因", after[2].ExportError);

        // 再次恢复不会重复处理
        Assert.Empty(await repo2.RecoverInterruptedExportsAsync(DateTimeOffset.Now, "再次恢复"));
    }

    [Fact]
    public async Task Sync_ScansNaturalOrder_NonRecursive_AndPreservesProgressOnRescan()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var input = Path.Combine(ws.Root, "input");
        var sub = Path.Combine(input, "sub");
        Directory.CreateDirectory(sub);
        foreach (var name in new[] { "10_夜景.mp4", "2_葛仙村.mp4", "1_重庆.mov", "说明.txt" })
            await File.WriteAllTextAsync(Path.Combine(input, name), "x");
        await File.WriteAllTextAsync(Path.Combine(sub, "3_子目录.mkv"), "x");
        var output = Path.Combine(ws.Root, "input_处理后");

        var first = await ws.SyncService.SyncAsync(input, recursive: false);
        Assert.Equal(3, first.AddedCount);
        Assert.Equal(0, first.RemovedCount);
        Assert.Equal(new[] { "1_重庆.mov", "2_葛仙村.mp4", "10_夜景.mp4" }, first.Videos.Select(v => v.FileName).ToArray());
        Assert.False(Directory.Exists(output)); // 扫描阶段不创建输出文件夹，留到「确认处理」

        var v2 = first.Videos[1];
        v2.Status = VideoStatus.InProgress;
        v2.PlaybackPositionMs = 5000;
        v2.InPointMs = 1000;
        v2.OutPointMs = 3000;
        v2.NextClipNumber = 4;
        await ws.Repo.UpdateVideoAsync(v2);
        var clip = new ClipItem
        {
            VideoId = v2.Id, Number = 2, StartMs = 1000, EndMs = 3000, ActualStartMs = 0, ActualEndMs = 4000,
            FileName = "2_葛仙村_002.mp4"
        };
        await ws.Repo.AddClipAsync(clip, Array.Empty<string>());
        await ws.Repo.SetCurrentVideoAsync(v2.Id);

        // 不递归重扫：保留 ID、状态、片段、编号
        var second = await ws.SyncService.SyncAsync(input + Path.DirectorySeparatorChar, recursive: false);
        Assert.Equal(0, second.AddedCount);
        Assert.Equal(0, second.RemovedCount);
        Assert.Equal(first.Videos.Select(v => v.Id), second.Videos.Select(v => v.Id));
        var v2Again = second.Videos[1];
        Assert.Equal(VideoStatus.InProgress, v2Again.Status);
        Assert.Equal(5000, v2Again.PlaybackPositionMs);
        Assert.Equal(4, v2Again.NextClipNumber);
        Assert.Equal(v2.Id, second.Project.CurrentVideoId);
        Assert.Single(await ws.Repo.GetClipsAsync(v2.Id));

        // 递归重扫：子目录新视频加入，原有进度不变
        var third = await ws.SyncService.SyncAsync(input, recursive: true);
        Assert.Equal(1, third.AddedCount);
        Assert.Equal(4, third.Videos.Count);
        Assert.Contains(third.Videos, v => v.FileName == "3_子目录.mkv");
        Assert.Equal(4, third.Videos.Single(v => v.Id == v2.Id).NextClipNumber);

        // 外部移除源文件后重扫：只返回仍扫描到的视频，不删除历史记录与片段
        File.Delete(Path.Combine(input, "2_葛仙村.mp4"));
        var fourth = await ws.SyncService.SyncAsync(input, recursive: true);
        Assert.Equal(0, fourth.RemovedCount);
        Assert.DoesNotContain(fourth.Videos, v => v.Id == v2.Id);
        Assert.Single(await ws.Repo.GetClipsAsync(v2.Id));
        Assert.Null(fourth.Project.CurrentVideoId);

        // 更换输入目录：开启新项目，旧视频不保留
        var input2 = Path.Combine(ws.Root, "input2");
        Directory.CreateDirectory(input2);
        await File.WriteAllTextAsync(Path.Combine(input2, "新项目.avi"), "x");
        var fifth = await ws.SyncService.SyncAsync(input2, recursive: false);
        Assert.Equal(1, fifth.AddedCount);
        var only = Assert.Single(fifth.Videos);
        Assert.Equal("新项目.avi", only.FileName);
        // 历史记录不因切换输入目录而被清理
        Assert.Contains(await ws.Repo.GetVideosAsync(), v => v.Id == v2.Id);
    }

    [Fact]
    public async Task Sync_RejectsInvalidDirectoryPairs()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var input = Path.Combine(ws.Root, "input");
        Directory.CreateDirectory(input);
        await File.WriteAllTextAsync(Path.Combine(input, "a.mp4"), "x");

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => ws.SyncService.SyncAsync(Path.Combine(ws.Root, "missing"), false));
        Assert.Equal(Path.Combine(ws.Root, "input_处理后"), PathSafety.BuildProcessedDirectory(input));
        Assert.NotEqual(input, PathSafety.BuildProcessedDirectory(input));
        Assert.False(PathSafety.IsSubdirectory(PathSafety.BuildProcessedDirectory(input), input));
    }
}
