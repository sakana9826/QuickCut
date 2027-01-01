using Microsoft.Data.Sqlite;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Data;
using QuickCut.Infrastructure.Media;
using QuickCut.Infrastructure.OnlineMedia.Data;
using QuickCut.Infrastructure.OnlineMedia.Services;
using Xunit;

namespace QuickCut.Tests;

/// <summary>V1.2：统一任务列表、本地文件夹任务、放弃当前视频、音频模式与数据库迁移。</summary>
public class V12TaskAndAudioTests
{
    // ==================== 本地文件夹任务与统一任务列表 ====================

    [Fact]
    public async Task LocalTask_EnsureAndSync_CreatesTaskScopedVideos_IsolatedFromLegacyAndOtherTasks()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);

        var dirA = Path.Combine(ws.Root, "folderA");
        var dirB = Path.Combine(ws.Root, "folderB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        await File.WriteAllTextAsync(Path.Combine(dirA, "a1.mp4"), "x");
        await File.WriteAllTextAsync(Path.Combine(dirA, "a2.mp4"), "x");
        await File.WriteAllTextAsync(Path.Combine(dirB, "b1.mp4"), "x");
        var outDir = Path.Combine(ws.Root, "out");

        var taskA = await service.EnsureTaskAsync(dirA, recursive: false);
        var syncA = await service.SyncTaskAsync(taskA);
        Assert.Equal("folderA", taskA.Name);
        Assert.Equal(Path.Combine(ws.Root, "folderA_处理后"), taskA.OutputDirectory);
        Assert.Equal(2, syncA.AddedCount);
        Assert.All(syncA.Videos, v => Assert.Equal(taskA.Id, v.TaskId));
        Assert.All(syncA.Videos, v => Assert.Equal(VideoSource.Local, v.Source));

        // 同一输入文件夹再次 Ensure → 复用已有任务，不新建
        var again = await service.EnsureTaskAsync(dirA + Path.DirectorySeparatorChar, recursive: false);
        Assert.Equal(taskA.Id, again.Id);

        // 第二个本地任务与第一个并存，互不清空
        var taskB = await service.EnsureTaskAsync(dirB, recursive: false);
        var syncB = await service.SyncTaskAsync(taskB);
        Assert.Single(syncB.Videos);
        Assert.Equal(2, (await ws.Repo.GetVideosByTaskAsync(taskA.Id)).Count);
        Assert.Single(await ws.Repo.GetVideosByTaskAsync(taskB.Id));

        // 旧版单一本地项目查询（GetVideosAsync）不受多任务影响；ResetProjectDataAsync 也不清理任务内视频
        Assert.Empty(await ws.Repo.GetVideosAsync());
        await ws.Repo.ResetProjectDataAsync(dirA, outDir);
        Assert.Equal(2, (await ws.Repo.GetVideosByTaskAsync(taskA.Id)).Count);

        // 重扫：保留已有记录 ID、状态与片段，新增新文件
        var a1 = syncA.Videos[0];
        a1.Status = VideoStatus.InProgress;
        a1.PlaybackPositionMs = 4200;
        await ws.Repo.UpdateVideoAsync(a1);
        await File.WriteAllTextAsync(Path.Combine(dirA, "a3.mp4"), "x");
        var rescan = await service.SyncTaskAsync(await ws.Repo.GetTaskAsync(taskA.Id) ?? taskA);
        Assert.Equal(1, rescan.AddedCount);
        Assert.Equal(0, rescan.RemovedCount);
        Assert.Equal(3, rescan.Videos.Count);
        Assert.Equal(4200, rescan.Videos.Single(v => v.Id == a1.Id).PlaybackPositionMs);

        // 源文件被外部移除后重扫：只列出当前扫描到的视频，历史记录不主动删除（原始文件永不触碰）
        File.Delete(Path.Combine(dirA, "a3.mp4"));
        var afterDelete = await service.SyncTaskAsync(rescan.Task);
        Assert.Equal(0, afterDelete.RemovedCount);
        Assert.Equal(2, afterDelete.Videos.Count);
    }

    [Fact]
    public async Task LocalTask_Abandon_DeletesUnexportedClips_KeepsExportedRecord_AndMarksAbandoned()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var service = new LocalTaskService(ws.Repo, ws.Scanner);
        var dir = Path.Combine(ws.Root, "input");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "v1.mp4"), "x");
        await File.WriteAllTextAsync(Path.Combine(dir, "v2.mp4"), "x");
        var outDir = Path.Combine(ws.Root, "out");

        var task = await service.EnsureTaskAsync(dir, recursive: false);
        var sync = await service.SyncTaskAsync(task);
        var v1 = sync.Videos[0];
        var v2 = sync.Videos[1];

        // v1：1 个已导出片段 + 1 个未导出片段；v2：只有未导出片段
        await ws.Repo.AddClipAsync(new ClipItem { Id = "c1", VideoId = v1.Id, Number = 1, FileName = "v1_001.mp4", ExportStatus = ClipExportStatus.Exported, ExportedPath = Path.Combine(outDir, "v1_001.mp4") }, Array.Empty<string>());
        await ws.Repo.AddClipAsync(new ClipItem { Id = "c2", VideoId = v1.Id, Number = 2, FileName = "v1_002.mp4", ExportStatus = ClipExportStatus.NotExported }, Array.Empty<string>());
        await ws.Repo.AddClipAsync(new ClipItem { Id = "c3", VideoId = v2.Id, Number = 1, FileName = "v2_001.mp4", ExportStatus = ClipExportStatus.Failed }, Array.Empty<string>());

        var (kept, removed) = await service.AbandonTaskAsync(task.Id);

        Assert.Equal(1, kept);          // 保留 1 个已导出片段
        Assert.Equal(1, removed);       // v2 没有已导出片段 → 视频记录被移除
        Assert.NotNull(await ws.Repo.GetClipAsync("c1"));
        Assert.Null(await ws.Repo.GetClipAsync("c2"));
        Assert.Null(await ws.Repo.GetClipAsync("c3"));
        var remaining = await ws.Repo.GetVideosByTaskAsync(task.Id);
        Assert.Equal(v1.Id, Assert.Single(remaining).Id);
        Assert.False(remaining[0].IsCompleted);
        Assert.Equal(VideoResultKind.None, remaining[0].ResultKind);
        // 原始视频文件绝不被删除
        Assert.True(File.Exists(Path.Combine(dir, "v1.mp4")));
        Assert.True(File.Exists(Path.Combine(dir, "v2.mp4")));
        Assert.Equal(ProjectTaskStatus.Abandoned, (await ws.Repo.GetTaskAsync(task.Id))!.Status);
    }

    [Fact]
    public async Task TaskBoard_ProjectsLocalTaskAndOnlineTask_WithStatusesAndCounts()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var onlineStore = new SqliteOnlineTaskStore(ws.Paths.DatabasePath);
        await onlineStore.InitializeAsync();
        var board = new TaskBoardService(ws.Repo, onlineStore);
        var localTasks = new LocalTaskService(ws.Repo, ws.Scanner);

        var dir = Path.Combine(ws.Root, "input");
        Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(Path.Combine(dir, "1.mp4"), "x");
        var outDir = Path.Combine(ws.Root, "out");
        var task = await localTasks.EnsureTaskAsync(dir, false);
        var sync = await localTasks.SyncTaskAsync(task);

        // 下载完成但尚未粗剪的在线任务
        var now = DateTimeOffset.Now;
        await onlineStore.AddAsync(new DownloadTask
        {
            Id = "online1", Url = "https://www.bilibili.com/video/BV1xx", Platform = OnlinePlatform.Bilibili,
            RemoteId = "BV1xx", Title = "在线音频测试", Uploader = "作者A", MediaMode = MediaMode.Audio,
            AudioFormat = AudioFormats.Mp3, Status = DownloadStatus.Completed, FilePath = Path.Combine(ws.Root, "cache", "a.m4a"),
            CreatedAt = now, UpdatedAt = now.AddMinutes(1)
        });
        // 等待下载的任务
        await onlineStore.AddAsync(new DownloadTask
        {
            Id = "online2", Url = "https://www.youtube.com/watch?v=abc", Platform = OnlinePlatform.YouTube,
            RemoteId = "abc", Title = "排队中的视频", Status = DownloadStatus.Ready,
            CreatedAt = now, UpdatedAt = now.AddMinutes(2)
        });

        var items = await board.GetBoardAsync();
        Assert.Equal(3, items.Count);

        var local = items.Single(i => i.Id == task.Id);
        Assert.False(local.IsOnline);
        Assert.Equal(ProjectTaskStatus.Waiting, local.Status);
        Assert.Equal(1, local.VideoTotal);
        Assert.Equal(0, local.VideoDone);
        Assert.Equal(dir, local.Subtitle);
        Assert.Contains("1.mp4", local.CurrentItemText);

        var audio = items.Single(i => i.Id == "online1");
        Assert.True(audio.IsOnline);
        Assert.Equal(MediaMode.Audio, audio.MediaMode);
        Assert.Equal("仅音频", audio.ModeText);
        Assert.Equal(ProjectTaskStatus.DownloadCompleted, audio.Status);
        Assert.Equal("bilibili", audio.Platform);
        Assert.Equal("作者A", audio.Author);
        Assert.Equal("已下载", audio.DownloadStatusText);

        var waiting = items.Single(i => i.Id == "online2");
        Assert.Equal(ProjectTaskStatus.Waiting, waiting.Status);

        // 视频完成后任务变为已完成
        var v = sync.Videos[0];
        v.Status = VideoStatus.InProgress;
        await ws.Repo.UpdateVideoAsync(v);
        await localTasks.RefreshStatsAsync(task.Id);
        Assert.NotEqual(ProjectTaskStatus.Completed, (await board.GetBoardAsync()).Single(i => i.Id == task.Id).Status);

        v.Status = VideoStatus.Completed;
        v.ResultKind = VideoResultKind.Trimmed;
        v.ExportedResultKind = VideoResultKind.Trimmed;
        v.ExportedAt = DateTimeOffset.Now;
        v.CompletedAt = DateTimeOffset.Now;
        await ws.Repo.UpdateVideoAsync(v);
        await localTasks.RefreshStatsAsync(task.Id);
        var afterDone = (await board.GetBoardAsync()).Single(i => i.Id == task.Id);
        Assert.Equal(ProjectTaskStatus.Completed, afterDone.Status);
        Assert.Equal(100, afterDone.ProgressPercent);

        // 启动恢复：运行中状态回落为已暂停
        var t = (await ws.Repo.GetTaskAsync(task.Id))!;
        t.Status = ProjectTaskStatus.Cutting;
        await ws.Repo.UpsertTaskAsync(t);
        Assert.Equal(1, await board.RecoverStaleTasksAsync());
        Assert.Equal(ProjectTaskStatus.Paused, (await ws.Repo.GetTaskAsync(task.Id))!.Status);
    }

    // ==================== 数据库迁移 ====================

    [Fact]
    public async Task Migration_OldDatabaseWithoutTasksTableAndTaskIdColumn_IsUpgradedAndUsable()
    {
        var root = Path.Combine(TestPaths.TmpRoot, "mig_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "quickcut.db");
        try
        {
            // 模拟旧版本数据库：videos 没有 task_id 列，也没有 tasks 表
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE videos (
                        id TEXT PRIMARY KEY, file_path TEXT NOT NULL, file_name TEXT NOT NULL, base_name TEXT NOT NULL,
                        extension TEXT NOT NULL, sort_index INTEGER NOT NULL DEFAULT 0, duration_ms INTEGER NOT NULL DEFAULT 0,
                        video_codec TEXT NULL, audio_codec TEXT NULL, width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0,
                        avg_fps REAL NOT NULL DEFAULT 0, nominal_fps REAL NOT NULL DEFAULT 0, is_vfr INTEGER NOT NULL DEFAULT 0,
                        file_size_bytes INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0,
                        playback_position_ms INTEGER NOT NULL DEFAULT 0, in_point_ms INTEGER NULL, out_point_ms INTEGER NULL,
                        next_clip_number INTEGER NOT NULL DEFAULT 1, error_message TEXT NULL, updated_at TEXT NOT NULL,
                        source TEXT NOT NULL DEFAULT 'local', online_task_id TEXT NULL, platform TEXT NULL
                    );
                    CREATE TABLE project (id INTEGER PRIMARY KEY CHECK (id = 1), input_dir TEXT NOT NULL DEFAULT '', output_dir TEXT NOT NULL DEFAULT '',
                        current_video_id TEXT NULL, updated_at TEXT NOT NULL);
                    INSERT INTO project (id, input_dir, output_dir, updated_at) VALUES (1, 'C:\\old', 'C:\\out', '2026-01-01T00:00:00.0000000+08:00');
                    INSERT INTO videos (id, file_path, file_name, base_name, extension, updated_at) VALUES ('old1', 'C:\\old\\a.mp4', 'a.mp4', 'a', '.mp4', '2026-01-01T00:00:00.0000000+08:00');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var repo = new QuickCutRepository(dbPath);
            await repo.InitializeAsync();

            // 旧数据仍可读取（默认本地项目查询仍只包含 task_id 为空的旧视频）
            var legacy = await repo.GetVideosAsync();
            Assert.Equal("old1", Assert.Single(legacy).Id);
            Assert.Null(legacy[0].TaskId);

            // 新表可用
            var task = new ProjectTask { Id = "t1", Name = "新任务", Source = "C:\\new", OutputDirectory = "C:\\out2", TaskType = ProjectTaskType.LocalFolder, MediaType = MediaMode.Video };
            await repo.UpsertTaskAsync(task);
            Assert.Equal("新任务", (await repo.GetTaskAsync("t1"))!.Name);

            // 任务内视频可写入 task_id 并可查询
            var v = new VideoItem { Id = "new1", FilePath = "C:\\new\\b.mp4", FileName = "b.mp4", BaseName = "b", Extension = ".mp4", TaskId = "t1" };
            await repo.AddVideoAsync(v);
            Assert.Equal("new1", Assert.Single(await repo.GetVideosByTaskAsync("t1")).Id);
            Assert.Equal("old1", Assert.Single(await repo.GetVideosAsync()).Id);

            // 删除任务只移除任务与任务内视频，不触碰旧数据
            await repo.DeleteTaskAsync("t1");
            Assert.Null(await repo.GetTaskAsync("t1"));
            Assert.Empty(await repo.GetVideosByTaskAsync("t1"));
            Assert.Equal("old1", Assert.Single(await repo.GetVideosAsync()).Id);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 忽略 */ }
        }
    }

    [Fact]
    public async Task OnlineStore_Migration_AddsMediaModeAndAudioFormatColumns()
    {
        var root = Path.Combine(TestPaths.TmpRoot, "omig_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var dbPath = Path.Combine(root, "quickcut.db");
        try
        {
            // 旧版 download_tasks（没有 media_mode / audio_format 列）
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE download_tasks (
                        id TEXT PRIMARY KEY, url TEXT NOT NULL, platform TEXT NOT NULL DEFAULT 'unknown', remote_id TEXT NOT NULL DEFAULT '',
                        extractor TEXT NOT NULL DEFAULT '', title TEXT NOT NULL DEFAULT '', uploader TEXT NOT NULL DEFAULT '',
                        duration_ms INTEGER NOT NULL DEFAULT 0, thumbnail_url TEXT NULL, thumbnail_path TEXT NULL,
                        format_selector TEXT NOT NULL DEFAULT 'best', format_label TEXT NOT NULL DEFAULT '', extension TEXT NULL,
                        video_width INTEGER NOT NULL DEFAULT 0, video_height INTEGER NOT NULL DEFAULT 0, estimated_size_bytes INTEGER NULL,
                        status TEXT NOT NULL DEFAULT 'ready', progress_percent REAL NOT NULL DEFAULT 0, downloaded_bytes INTEGER NULL,
                        total_bytes INTEGER NULL, speed_bps REAL NULL, eta_seconds REAL NULL, phase TEXT NOT NULL DEFAULT '等待下载',
                        file_path TEXT NULL, file_size_bytes INTEGER NOT NULL DEFAULT 0, error_message TEXT NULL, error_detail TEXT NULL,
                        source_video_id TEXT NULL, sort_order INTEGER NOT NULL DEFAULT 0, in_queue INTEGER NOT NULL DEFAULT 1,
                        formats_json TEXT NOT NULL DEFAULT '[]', created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
                        started_at TEXT NULL, completed_at TEXT NULL
                    );
                    INSERT INTO download_tasks (id, url, title, created_at, updated_at) VALUES ('oldtask', 'https://www.bilibili.com/video/BV1', '旧任务', '2026-01-01T00:00:00.0000000+08:00', '2026-01-01T00:00:00.0000000+08:00');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var store = new SqliteOnlineTaskStore(dbPath);
            await store.InitializeAsync();

            var old = await store.GetTaskAsync("oldtask");
            Assert.NotNull(old);
            Assert.Equal(MediaMode.Video, old!.MediaMode);
            Assert.Equal(AudioFormats.Original, old.AudioFormat);

            var audio = new DownloadTask { Id = "audiotask", Url = "https://www.bilibili.com/video/BV2", MediaMode = MediaMode.Audio, AudioFormat = AudioFormats.Wav };
            await store.AddAsync(audio);
            var roundTrip = await store.GetTaskAsync("audiotask");
            Assert.Equal(MediaMode.Audio, roundTrip!.MediaMode);
            Assert.Equal(AudioFormats.Wav, roundTrip.AudioFormat);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 忽略 */ }
        }
    }

    // ==================== 音频模式与音频导出参数 ====================

    [Fact]
    public void AudioFormats_Normalize_AndTitles()
    {
        Assert.Equal(AudioFormats.Original, AudioFormats.Normalize(null));
        Assert.Equal(AudioFormats.Original, AudioFormats.Normalize("unknown"));
        Assert.Equal(AudioFormats.Mp3, AudioFormats.Normalize("MP3"));
        Assert.Equal(AudioFormats.M4a, AudioFormats.Normalize("m4a"));
        Assert.Equal(AudioFormats.Wav, AudioFormats.Normalize("wav"));
        Assert.Contains("原始", AudioFormats.Title("original"));
    }

    [Fact]
    public void AudioClipPlanner_UsesRequestedRangeWithoutKeyframeSnapping()
    {
        var plan = AudioClipPlanner.Plan(12_345, 45_678, 180_000);
        Assert.Equal(12_345, plan.ActualStartMs);
        Assert.Equal(45_678, plan.ActualEndMs);
        Assert.False(plan.Snapped);
        Assert.Equal(33_333, plan.ActualDurationMs);

        // 超出时长时夹在 [0, duration] 内
        var clamped = AudioClipPlanner.Plan(150_000, 999_999, 180_000);
        Assert.Equal(150_000, clamped.ActualStartMs);
        Assert.Equal(180_000, clamped.ActualEndMs);
    }

    [Fact]
    public void AudioExportArguments_UseAudioStreamCopy_WithoutVideoMapping()
    {
        var source = new MediaInfo { FilePath = @"C:\cache\song.m4a", DurationMs = 120_000, VideoCodec = "", AudioCodec = "aac", Width = 0, Height = 0, HasVideo = false, AudioStreams = 1 };
        var plan = AudioClipPlanner.Plan(5_000, 15_000, 120_000);
        var args = ClipExportService.BuildAudioFfmpegArguments(source, plan, @"C:\out\song_001.m4a");

        Assert.Contains("-vn", args);
        Assert.Contains("0:a:0", args);
        Assert.Equal("copy", args[args.ToList().IndexOf("-c:a") + 1]);
        Assert.Contains("-ss", args);
        Assert.Contains("-t", args);
        Assert.Equal("10.000", args[args.ToList().IndexOf("-t") + 1]);
        Assert.DoesNotContain("0:v:0", args);
        Assert.DoesNotContain("libx264", args);
        Assert.DoesNotContain("libmp3lame", args);
        Assert.DoesNotContain("aac", args); // 不出现重编码音频编码器参数
        Assert.Equal(@"C:\out\song_001.m4a", args[^1]);
    }

    [Fact]
    public async Task AudioMode_AddUrl_SetsAudioTask_AndDownload_CreatesAudioOnlyVideo()
    {
        var resolver = new OnlineDownloadServiceTests.FakeResolver();
        DownloadRequest? captured = null;
        resolver.DownloadHandler = async (request, progress, ct) =>
        {
            captured = request;
            Directory.CreateDirectory(request.OutputDirectory);
            var path = Path.Combine(request.OutputDirectory, "video.m4a");
            await File.WriteAllBytesAsync(path, new byte[4096], ct);
            progress?.Report(new DownloadProgress { TaskId = request.TaskId, Phase = "下载完成", DownloadedBytes = 4096, TotalBytes = 4096, Percent = 100 });
            return new DownloadResult { FilePath = path, SizeBytes = 4096 };
        };
        var analyzer = new OnlineDownloadServiceTests.FakeAnalyzer
        {
            Handler = path => new MediaInfo
            {
                FilePath = path, DurationMs = 180_000, VideoCodec = "", AudioCodec = "aac", Width = 0, Height = 0,
                HasVideo = false, AudioStreams = 1, AudioBitRateBps = 128_000, FileSizeBytes = 4096
            }
        };
        await using var env = await OnlineDownloadServiceTests.Env.CreateAsync(resolver, analyzer);

        var added = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1GJ411x7h7", MediaMode.Audio, AudioFormats.Original);
        Assert.True(added.IsNew);
        Assert.Equal(MediaMode.Audio, added.Task.MediaMode);
        Assert.Equal(AudioFormats.Original, added.Task.AudioFormat);
        Assert.Equal("bestaudio/best", added.Task.FormatSelector);
        Assert.Contains("仅音频", added.Task.FormatLabel);
        Assert.Equal(0, added.Task.VideoWidth);

        var done = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Completed, done!.Status);
        Assert.NotNull(captured);
        Assert.Equal(MediaMode.Audio, captured!.MediaMode);
        Assert.Equal(AudioFormats.Original, captured.AudioFormat);

        var video = Assert.Single(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
        Assert.True(video.IsAudioOnly);
        Assert.Null(video.VideoCodec);
        Assert.Equal(0, video.Width);
        Assert.Equal("aac", video.AudioCodec);
        Assert.Equal(180_000, video.DurationMs);
        Assert.Equal(".m4a", video.Extension);

        // 同链接再以视频模式加入：媒体模式不同，不复用音频任务/缓存，另建任务
        var videoTask = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1GJ411x7h7", MediaMode.Video, AudioFormats.Original);
        Assert.True(videoTask.IsNew);
        Assert.NotEqual(added.Task.Id, videoTask.Task.Id);
        Assert.Equal(MediaMode.Video, videoTask.Task.MediaMode);
        Assert.Equal("bestaudio/best", added.Task.FormatSelector);
    }

    [Fact]
    public async Task SetAudioFormat_UpdatesAudioSelector_AndRejectsCompletedTask()
    {
        await using var env = await OnlineDownloadServiceTests.Env.CreateAsync();
        var added = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1GJ411x7h7", MediaMode.Audio, AudioFormats.Original);

        var changed = await env.Service.SetAudioFormatAsync(added.Task.Id, AudioFormats.Mp3);
        Assert.NotNull(changed);
        Assert.Equal(MediaMode.Audio, changed!.MediaMode);
        Assert.Equal(AudioFormats.Mp3, changed.AudioFormat);
        Assert.Equal("bestaudio/best", changed.FormatSelector);
        Assert.Contains("MP3", changed.FormatLabel);
        Assert.Equal("mp3", changed.Extension);

        // 持久化
        var stored = await env.Store.GetTaskAsync(added.Task.Id);
        Assert.Equal(AudioFormats.Mp3, stored!.AudioFormat);

        // 下载完成后不可再改格式
        var done = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Completed, done!.Status);
        Assert.Null(await env.Service.SetAudioFormatAsync(added.Task.Id, AudioFormats.Wav));

        // 切换到视频模式后恢复最佳画质选择器
        var added2 = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1GJ411x7h8", MediaMode.Audio, AudioFormats.Wav);
        Assert.Equal("wav", added2.Task.Extension);
        var switched = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1GJ411x7h8", MediaMode.Video, AudioFormats.Original);
        Assert.Equal(MediaMode.Video, switched.Task.MediaMode);
        Assert.StartsWith("30080", switched.Task.FormatSelector);
    }
}
