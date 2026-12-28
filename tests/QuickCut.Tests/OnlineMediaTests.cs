using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure.Data;
using QuickCut.Infrastructure.OnlineMedia.Data;
using QuickCut.Infrastructure.OnlineMedia.Resolver;
using QuickCut.Infrastructure.OnlineMedia.Services;

namespace QuickCut.Tests;

// ============================ 链接与平台识别 ============================

public class OnlineUrlParserTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=jNQXAC9IVRw", OnlinePlatform.YouTube)]
    [InlineData("https://youtu.be/jNQXAC9IVRw", OnlinePlatform.YouTube)]
    [InlineData("https://www.youtube.com/shorts/abc123", OnlinePlatform.YouTube)]
    [InlineData("https://www.bilibili.com/video/BV1GJ411x7h7", OnlinePlatform.Bilibili)]
    [InlineData("https://b23.tv/abc123", OnlinePlatform.Bilibili)]
    [InlineData("https://www.xiaohongshu.com/explore/6411cf99000000001300b6d9", OnlinePlatform.Xiaohongshu)]
    [InlineData("https://xhslink.com/a/abc", OnlinePlatform.Xiaohongshu)]
    [InlineData("https://www.douyin.com/video/6961737553342991651", OnlinePlatform.Douyin)]
    [InlineData("https://v.douyin.com/abcdef/", OnlinePlatform.Douyin)]
    [InlineData("https://www.tiktok.com/@tiktok/video/7722257662485875999", OnlinePlatform.TikTok)]
    public void DetectPlatform_KnownHosts(string url, OnlinePlatform expected)
    {
        Assert.Equal(expected, OnlineUrlParser.DetectPlatform(url));
    }

    [Theory]
    [InlineData("https://vimeo.com/12345")]
    [InlineData("https://example.com/video")]
    [InlineData("")]
    public void DetectPlatform_UnknownHosts(string url)
    {
        Assert.Equal(OnlinePlatform.Unknown, OnlineUrlParser.DetectPlatform(url));
    }

    [Fact]
    public void ExtractUrl_FromShareText_TrimsChinesePunctuation()
    {
        var ok = OnlineUrlParser.TryExtractUrl("【标题】快来看 https://www.bilibili.com/video/BV1GJ411x7h7?share_source=copy，复制打开", out var url, out var error);
        Assert.True(ok, error);
        Assert.Equal("https://www.bilibili.com/video/BV1GJ411x7h7?share_source=copy", url);
    }

    [Fact]
    public void ExtractUrl_FromBvidOnly_ExpandsToBilibili()
    {
        var ok = OnlineUrlParser.TryExtractUrl("BV1GJ411x7h7", out var url, out _);
        Assert.True(ok);
        Assert.Equal("https://www.bilibili.com/video/BV1GJ411x7h7", url);
    }

    [Fact]
    public void ExtractUrl_WithoutScheme_AddsHttps()
    {
        var ok = OnlineUrlParser.TryExtractUrl("youtu.be/jNQXAC9IVRw", out var url, out _);
        Assert.True(ok);
        Assert.Equal("https://youtu.be/jNQXAC9IVRw", url);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("这不是链接")]
    [InlineData("ftp://example.com/video.mp4")]
    public void ExtractUrl_InvalidInput_ReturnsFriendlyError(string input)
    {
        var ok = OnlineUrlParser.TryExtractUrl(input, out _, out var error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.Contains("链接", error);
    }

    [Fact]
    public void ValidateSupported_UnsupportedPlatform_HasFriendlyMessage()
    {
        OnlineUrlParser.ValidateSupported("https://vimeo.com/12345", out var platform, out var error);
        Assert.Equal(OnlinePlatform.Unknown, platform);
        Assert.Contains("暂不支持该平台", error);
        Assert.Contains("YouTube", error);
        Assert.Contains("Bilibili", error);
    }
}

// ============================ 错误映射 ============================

public class OnlineErrorMapperTests
{
    [Theory]
    [InlineData("ERROR: Sign in to confirm you're not a bot. Use --cookies-from-browser", OnlineErrorKind.LoginRequired)]
    [InlineData("ERROR: [youtube] Fresh cookies (not necessarily logged in) are needed", OnlineErrorKind.CookiesRequired)]
    [InlineData("ERROR: [Errno 28] No space left on device", OnlineErrorKind.DiskFull)]
    [InlineData("ERROR: No video formats found!", OnlineErrorKind.NoFormats)]
    [InlineData("ERROR: [Merger] Merging formats failed with ffmpeg", OnlineErrorKind.MergeFailed)]
    [InlineData("ERROR: This video is private", OnlineErrorKind.PrivateVideo)]
    [InlineData("ERROR: The uploader has not made this video available in your country", OnlineErrorKind.GeoRestricted)]
    [InlineData("ERROR: Video unavailable", OnlineErrorKind.Deleted)]
    [InlineData("ERROR: unable to download video data: HTTP Error 403: Forbidden", OnlineErrorKind.AccessDenied)]
    [InlineData("ERROR: Unsupported URL: https://example.com/x", OnlineErrorKind.InvalidUrl)]
    public void Map_KnownFailures_ReturnsKindAndFriendlyMessage(string raw, OnlineErrorKind expected)
    {
        var (message, kind) = OnlineErrorMapper.Map(raw, downloadPhase: false);
        Assert.Equal(expected, kind);
        Assert.False(string.IsNullOrWhiteSpace(message));
        Assert.DoesNotContain("ERROR:", message);
        Assert.DoesNotContain("Traceback", message);
        Assert.NotEqual(OnlineErrorMapper.ParseFallback, message);
    }

    [Fact]
    public void Map_UnknownRaw_FallsBackToReadableMessage()
    {
        var parse = OnlineErrorMapper.Map("ERROR: something totally unexpected happened xyz-123", downloadPhase: false);
        Assert.Equal(OnlineErrorKind.Unknown, parse.Kind);
        Assert.Equal(OnlineErrorMapper.ParseFallback, parse.Message);

        var download = OnlineErrorMapper.Map("ERROR: something totally unexpected happened xyz-123", downloadPhase: true, OnlinePlatform.Douyin);
        Assert.Equal(OnlineErrorKind.Unknown, download.Kind);
        Assert.Equal(OnlineErrorMapper.DownloadFallback, download.Message);
    }

    [Fact]
    public void ExtractSummary_TakesLastErrorLineWithoutPrefix()
    {
        var raw = "WARNING: blah\nERROR: first problem\nsome line\nERROR: final problem here\n";
        var summary = OnlineErrorMapper.ExtractSummary(raw);
        Assert.Equal("final problem here", summary);
    }
}

// ============================ 文案与格式 ============================

public class OnlineFormatTextTests
{
    [Theory]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1024 * 1024, "1 MB")]
    [InlineData(1024L * 1024 * 1024, "1 GB")]
    public void FormatBytes_Works(long bytes, string expected) => Assert.Equal(expected, MediaFormat.FormatBytes(bytes));

    [Fact]
    public void FormatSpeed_InvalidValues_ReturnEmpty()
    {
        Assert.Equal("", MediaFormat.FormatSpeed(null));
        Assert.Equal("", MediaFormat.FormatSpeed(0));
        Assert.Equal("", MediaFormat.FormatSpeed(-5));
        Assert.Equal("", MediaFormat.FormatSpeed(double.NaN));
        Assert.Equal("", MediaFormat.FormatSpeed(double.PositiveInfinity));
        Assert.Equal("2 KB/s", MediaFormat.FormatSpeed(2048));
    }

    [Theory]
    [InlineData(0, "00:00")]
    [InlineData(65, "01:05")]
    [InlineData(3661, "1:01:01")]
    public void FormatDuration_Works(long seconds, string expected) => Assert.Equal(expected, MediaFormat.FormatDuration(seconds));

    [Fact]
    public void SanitizeBaseName_MakesLegalWindowsName()
    {
        var name = OnlineFileName.SanitizeBaseName("测试:视频/标题?*|<>\"", "fallback");
        Assert.DoesNotContain(":", name);
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("?", name);
        Assert.True(name.Length > 0 && name.Length <= OnlineFileName.MaxTitleLength);
        Assert.Equal("在线视频", OnlineFileName.SanitizeBaseName("   ", ""));
        Assert.Equal(".mp4", OnlineFileName.NormalizeExtension("mp4"));
        Assert.Equal(".webm", OnlineFileName.NormalizeExtension(".WEBM"));
        Assert.Equal(".mp4", OnlineFileName.NormalizeExtension(""));
    }
}

// ============================ yt-dlp JSON 解析 ============================

public class YtDlpJsonParserTests
{
    private const string SampleJson = """
    {
      "id": "BV1GJ411x7h7",
      "extractor_key": "BiliBili",
      "webpage_url": "https://www.bilibili.com/video/BV1GJ411x7h7",
      "title": "【官方 MV】Never Gonna Give You Up",
      "uploader": "索尼音乐中国",
      "duration": 212.393,
      "thumbnail": "https://example.com/cover.jpg",
      "formats": [
        {"format_id":"30016","ext":"mp4","vcodec":"avc1.640028","acodec":"none","width":1920,"height":1080,"fps":30,"filesize":50000000},
        {"format_id":"30080","ext":"mp4","vcodec":"avc1.640028","acodec":"none","width":1920,"height":1080,"fps":60,"filesize":70000000},
        {"format_id":"30112","ext":"mp4","vcodec":"hev1.1.6.L150","acodec":"none","width":1920,"height":1080,"fps":30,"filesize":40000000},
        {"format_id":"30032","ext":"mp4","vcodec":"avc1.64001F","acodec":"none","width":1280,"height":720,"fps":30,"filesize":20000000},
        {"format_id":"30064","ext":"mp4","vcodec":"avc1.64001F","acodec":"none","width":1280,"height":720,"fps":60,"filesize":26000000},
        {"format_id":"30280","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":192,"filesize":5000000},
        {"format_id":"30232","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":128,"filesize":3000000},
        {"format_id":"30216","ext":"m4a","vcodec":"none","acodec":"mp4a.40.2","abr":64,"filesize":1500000},
        {"format_id":"sb0","ext":"mhtml","vcodec":"none","acodec":"none","format_note":"storyboard"},
        {"format_id":"download_addr-0","ext":"mp4","vcodec":"h264","acodec":"aac","width":1080,"height":1920}
      ]
    }
    """;

    [Fact]
    public void Parse_DashFormats_BuildsBestFirstSelectorWithMatchingAudio()
    {
        var info = YtDlpJsonParser.Parse(SampleJson);

        Assert.Equal(OnlinePlatform.Bilibili, info.Platform);
        Assert.Equal("BV1GJ411x7h7", info.RemoteId);
        Assert.Equal("【官方 MV】Never Gonna Give You Up", info.Title);
        Assert.Equal("索尼音乐中国", info.Uploader);
        Assert.Equal(212393, info.DurationMs);
        Assert.Equal("https://example.com/cover.jpg", info.ThumbnailUrl);

        // 1080p 同分辨率选 H.264/MP4（兼容性优先），且只保留最佳一档；720p 同样只保留最佳一档
        Assert.Equal(2, info.Formats.Count);
        var best = info.Formats[0];
        Assert.True(best.IsBest);
        Assert.Equal(1920, best.Width);
        Assert.Equal(1080, best.Height);
        Assert.Equal("H.264", best.VideoCodec);
        Assert.Equal("AAC", best.AudioCodec);
        Assert.Equal("mp4", best.Extension);
        Assert.Contains("30080", best.FormatId);
        Assert.Contains("30080+30280", best.Id);
        Assert.Contains("bestaudio", best.Id);
        Assert.Equal(70_000_000 + 5_000_000, best.EstimatedSizeBytes);
        Assert.Contains("最佳画质", best.Label);
        Assert.Contains("H.264", best.Label);
        Assert.Contains("MP4", best.Label);

        var second = info.Formats[1];
        Assert.False(second.IsBest);
        Assert.Equal(1280, second.Width);
        Assert.Equal(720, second.Height);
        Assert.DoesNotContain("download_addr", second.FormatId);
        Assert.Contains("720p", second.Label);
        Assert.All(info.Formats, f =>
        {
            Assert.DoesNotContain("mhtml", f.Extension);
            Assert.False(f.FormatId.StartsWith("download", StringComparison.OrdinalIgnoreCase));
        });
    }

    [Fact]
    public void Parse_NoFormats_ReturnsSingleBestAutoFormat()
    {
        var json = """{"id":"x1","extractor_key":"Generic","title":"Hi","formats":[]}""";
        var info = YtDlpJsonParser.Parse(json);
        var fmt = Assert.Single(info.Formats);
        Assert.True(fmt.IsBest);
        Assert.Equal("best", fmt.Id);
        Assert.Contains("最佳画质", fmt.Label);
        Assert.Equal("mp4", fmt.Extension);
    }

    [Fact]
    public void Parse_Playlist_ThrowsPlaylistNotSupported()
    {
        var json = """{"_type":"playlist","title":"合集","entries":[{"id":"a"},{"id":"b"}]}""";
        var ex = Assert.Throws<OnlineMediaException>(() => YtDlpJsonParser.Parse(json));
        Assert.Equal(OnlineErrorKind.PlaylistNotSupported, ex.Kind);
        Assert.Contains("播放列表", ex.Message);
    }

    [Fact]
    public void Parse_Live_ThrowsLiveNotSupported()
    {
        var json = """{"id":"live1","extractor_key":"YouTube","is_live":true,"formats":[]}""";
        var ex = Assert.Throws<OnlineMediaException>(() => YtDlpJsonParser.Parse(json));
        Assert.Equal(OnlineErrorKind.LiveNotSupported, ex.Kind);
        Assert.Contains("直播", ex.Message);
    }

    [Fact]
    public void Parse_InvalidJson_ThrowsFriendlyError()
    {
        var ex = Assert.Throws<OnlineMediaException>(() => YtDlpJsonParser.Parse("not-json"));
        Assert.Equal(OnlineErrorKind.Unknown, ex.Kind);
        Assert.Equal(OnlineErrorMapper.ParseFallback, ex.Message);
    }

    [Fact]
    public void Parse_PlatformInferredFromExtractor()
    {
        Assert.Equal(OnlinePlatform.TikTok, YtDlpJsonParser.Parse("""{"id":"1","extractor_key":"TikTok","formats":[]}""").Platform);
        Assert.Equal(OnlinePlatform.Douyin, YtDlpJsonParser.Parse("""{"id":"2","extractor_key":"Douyin","formats":[]}""").Platform);
        Assert.Equal(OnlinePlatform.Xiaohongshu, YtDlpJsonParser.Parse("""{"id":"3","extractor":"XiaoHongShu","formats":[]}""").Platform);
        Assert.Equal(OnlinePlatform.YouTube, YtDlpJsonParser.Parse("""{"id":"4","extractor_key":"Youtube","formats":[]}""").Platform);
    }
}

// ============================ SQLite 任务存储 ============================

public class OnlineTaskStoreTests
{
    private static SqliteOnlineTaskStore CreateStore(out string dbPath)
    {
        var dir = Path.Combine(TestPaths.TmpRoot, "store_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(dir);
        dbPath = Path.Combine(dir, "tasks.db");
        return new SqliteOnlineTaskStore(dbPath);
    }

    private static DownloadTask SampleTask(string id, string remoteId = "rid1") => new()
    {
        Id = id,
        Url = "https://www.bilibili.com/video/BV1GJ411x7h7",
        Platform = OnlinePlatform.Bilibili,
        RemoteId = remoteId,
        Extractor = "BiliBili",
        Title = "测试视频",
        Uploader = "UP主",
        DurationMs = 123456,
        ThumbnailUrl = "https://example.com/a.jpg",
        FormatSelector = "30080+30280/30080+bestaudio/best",
        FormatLabel = "最佳画质 · 60fps · H.264 · AAC · MP4 · 约 75 MB",
        Extension = "mp4",
        EstimatedSizeBytes = 75_000_000,
        SortOrder = 3,
        Formats = new List<MediaFormat>
        {
            new() { Id = "30080+30280/30080+bestaudio/best", FormatId = "30080", Label = "最佳画质", Width = 1920, Height = 1080, Fps = 60, Extension = "mp4", VideoCodec = "H.264", AudioCodec = "AAC", EstimatedSizeBytes = 75_000_000, IsBest = true }
        }
    };

    [Fact]
    public async Task AddGetUpdate_RoundTripsAllFields()
    {
        var store = CreateStore(out _);
        var task = SampleTask("t1");
        task.Status = DownloadStatus.Completed;
        task.ProgressPercent = 100;
        task.FilePath = @"C:\cache\video.mp4";
        task.FileSizeBytes = 123;
        task.CompletedAt = DateTimeOffset.Now;
        task.InQueue = false;
        await store.AddAsync(task);

        var loaded = await store.GetTaskAsync("t1");
        Assert.NotNull(loaded);
        Assert.Equal(OnlinePlatform.Bilibili, loaded!.Platform);
        Assert.Equal("测试视频", loaded.Title);
        Assert.Equal(DownloadStatus.Completed, loaded.Status);
        Assert.Equal(@"C:\cache\video.mp4", loaded.FilePath);
        Assert.False(loaded.InQueue);
        Assert.Single(loaded.Formats);
        Assert.Equal("30080", loaded.Formats[0].FormatId);

        loaded.Title = "改名";
        loaded.Status = DownloadStatus.Failed;
        loaded.ErrorMessage = "下载失败";
        await store.UpdateAsync(loaded);
        var again = await store.GetTaskAsync("t1");
        Assert.Equal("改名", again!.Title);
        Assert.Equal(DownloadStatus.Failed, again.Status);
        Assert.Equal("下载失败", again.ErrorMessage);

        await store.DeleteAsync("t1");
        Assert.Null(await store.GetTaskAsync("t1"));
    }

    [Fact]
    public async Task RemoteQueries_RespectQueueAndCompletedState()
    {
        var store = CreateStore(out _);
        var queued = SampleTask("q1", "same");
        await store.AddAsync(queued);

        var found = await store.FindByRemoteAsync(OnlinePlatform.Bilibili, "same");
        Assert.Equal("q1", found!.Id);
        Assert.Null(await store.FindCompletedByRemoteAsync(OnlinePlatform.Bilibili, "same"));

        // 移出队列的完成任务：队列查询不再命中，但缓存查询仍命中
        queued.InQueue = false;
        queued.Status = DownloadStatus.Completed;
        queued.FilePath = @"C:\cache\same.mp4";
        queued.CompletedAt = DateTimeOffset.Now;
        await store.UpdateAsync(queued);

        Assert.Null(await store.FindByRemoteAsync(OnlinePlatform.Bilibili, "same"));
        var cached = await store.FindCompletedByRemoteAsync(OnlinePlatform.Bilibili, "same");
        Assert.Equal("q1", cached!.Id);

        var all = await store.GetTasksAsync(includeRemoved: true);
        Assert.Single(all);
        Assert.Empty(await store.GetTasksAsync(includeRemoved: false));
    }

    [Fact]
    public async Task RecoverInterrupted_MarksDownloadingAsFailedWithResumeHint()
    {
        var store = CreateStore(out _);
        var downloading = SampleTask("d1", "r1");
        downloading.Status = DownloadStatus.Downloading;
        downloading.ProgressPercent = 42;
        await store.AddAsync(downloading);

        var ready = SampleTask("d2", "r2");
        await store.AddAsync(ready);

        var affected = await store.RecoverInterruptedAsync(DateTimeOffset.Now);
        Assert.Equal(1, affected);

        var loaded = await store.GetTaskAsync("d1");
        Assert.Equal(DownloadStatus.Failed, loaded!.Status);
        Assert.Contains("重试", loaded.ErrorMessage);
        Assert.Equal(DownloadStatus.Ready, (await store.GetTaskAsync("d2"))!.Status);
    }

    [Fact]
    public async Task NextSortOrder_Increments()
    {
        var store = CreateStore(out _);
        Assert.Equal(1, await store.GetNextSortOrderAsync());
        var t = SampleTask("a", "r");
        t.SortOrder = 1;
        await store.AddAsync(t);
        Assert.Equal(2, await store.GetNextSortOrderAsync());
    }
}

// ============================ 仓储来源隔离 ============================

public class OnlineRepositoryIsolationTests
{
    [Fact]
    public async Task OnlineAndLocalVideos_AreIsolated_AndResetKeepsOnline()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var local = new VideoItem
        {
            Id = "local1", FilePath = @"C:\local\a.mp4", FileName = "a.mp4", BaseName = "a", Extension = ".mp4",
            Source = VideoSource.Local, SortIndex = 0
        };
        var online = new VideoItem
        {
            Id = "online1", FilePath = @"C:\cache\b.mp4", FileName = "b.mp4", BaseName = "b", Extension = ".mp4",
            Source = VideoSource.Online, OnlineTaskId = "task1", Platform = "bilibili", SortIndex = 0
        };
        await ws.Repo.AddVideoAsync(local);
        await ws.Repo.AddVideoAsync(online);
        await ws.Repo.AddClipAsync(new ClipItem { Id = "cl1", VideoId = "local1", Number = 1, FileName = "a_001.mp4" }, Array.Empty<string>());
        await ws.Repo.AddClipAsync(new ClipItem { Id = "co1", VideoId = "online1", Number = 1, FileName = "b_001.mp4" }, Array.Empty<string>());

        // 本地查询默认只返回本地来源；在线来源单独查询
        var locals = await ws.Repo.GetVideosAsync();
        Assert.Equal(new[] { "local1" }, locals.Select(v => v.Id).ToArray());
        var onlines = await ws.Repo.GetVideosAsync(VideoSource.Online);
        var got = Assert.Single(onlines);
        Assert.Equal("online1", got.Id);
        Assert.Equal("task1", got.OnlineTaskId);
        Assert.Equal("bilibili", got.Platform);
        Assert.True(got.IsOnline);

        // 按路径查找（大小写不敏感）
        var byPath = await ws.Repo.GetVideoByPathAsync(@"C:\CACHE\B.MP4");
        Assert.Equal("online1", byPath!.Id);

        // 重置本地项目数据不影响在线视频与在线片段
        await ws.Repo.ResetProjectDataAsync(@"C:\local", @"C:\out");
        Assert.Empty(await ws.Repo.GetVideosAsync(VideoSource.Local));
        Assert.Empty(await ws.Repo.GetAllClipsAsync().ContinueWith(t => t.Result.Where(c => c.VideoId == "local1").ToList()));
        var onlineAfter = Assert.Single(await ws.Repo.GetVideosAsync(VideoSource.Online));
        Assert.Equal("online1", onlineAfter.Id);
        Assert.NotNull(await ws.Repo.GetClipAsync("co1"));
    }
}

// ============================ 下载服务、缓存、队列 ============================

public class OnlineDownloadServiceTests
{
    internal sealed class FakeResolver : IOnlineMediaResolver
    {
        public OnlinePlatform Platform { get; set; } = OnlinePlatform.Bilibili;
        public string? RemoteIdOverride { get; set; }
        public string Title { get; set; } = "测试在线视频";
        public string Uploader { get; set; } = "测试作者";
        public List<MediaFormat> Formats { get; set; } = new()
        {
            new MediaFormat { Id = "30080+30280/30080+bestaudio/best", FormatId = "30080", Label = "最佳画质 · 60fps · H.264 · AAC · MP4 · 约 75 MB", Width = 1920, Height = 1080, Fps = 60, Extension = "mp4", VideoCodec = "H.264", AudioCodec = "AAC", EstimatedSizeBytes = 75_000_000, IsBest = true },
            new MediaFormat { Id = "30032+30280/30032+bestaudio/best", FormatId = "30032", Label = "720p · 30fps · H.264 · AAC · MP4 · 约 30 MB", Width = 1280, Height = 720, Fps = 30, Extension = "mp4", VideoCodec = "H.264", AudioCodec = "AAC", EstimatedSizeBytes = 30_000_000 }
        };
        public int InfoCalls;
        public int DownloadCalls;
        public int CancelCalls;
        public TaskCompletionSource? DownloadStarted;
        public Func<DownloadRequest, IProgress<DownloadProgress>?, CancellationToken, Task<DownloadResult>>? DownloadHandler;
        public Exception? DownloadException;

        private OnlineToolOptions _options = new();
        private DownloadStatusSnapshot _snapshot = new();
        private CancellationTokenSource? _activeCts;

        public void Configure(OnlineToolOptions options) => _options = options.Clone();
        public OnlinePlatform DetectPlatform(string url) => OnlineUrlParser.DetectPlatform(url);

        public Task<OnlineMediaInfo> GetVideoInfoAsync(string url, CancellationToken ct = default)
        {
            InfoCalls++;
            var rid = RemoteIdOverride ?? DeriveRemoteId(url);
            return Task.FromResult(new OnlineMediaInfo
            {
                RemoteId = rid,
                Platform = Platform,
                Extractor = Platform.ToString(),
                WebPageUrl = url,
                Title = Title,
                Uploader = Uploader,
                DurationMs = 60_000,
                ThumbnailUrl = "https://example.com/thumb.jpg",
                Formats = Formats.Select(f => new MediaFormat
                {
                    Id = f.Id, FormatId = f.FormatId, Label = f.Label, Width = f.Width, Height = f.Height, Fps = f.Fps,
                    Extension = f.Extension, VideoCodec = f.VideoCodec, AudioCodec = f.AudioCodec,
                    EstimatedSizeBytes = f.EstimatedSizeBytes, IsBest = f.IsBest
                }).ToList()
            });
        }

        private static string DeriveRemoteId(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
            var last = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last)) return last;
            return uri.Host + uri.AbsolutePath;
        }

        public async Task<IReadOnlyList<MediaFormat>> GetAvailableFormatsAsync(string url, CancellationToken ct = default)
            => (await GetVideoInfoAsync(url, ct)).Formats;

        public async Task<DownloadResult> DownloadAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default)
        {
            DownloadCalls++;
            _snapshot = new DownloadStatusSnapshot { TaskId = request.TaskId, IsDownloading = true, Phase = "正在下载", Percent = 0 };
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _activeCts = linked;
            DownloadStarted?.TrySetResult();
            try
            {
                if (DownloadHandler is not null)
                    return await DownloadHandler(request, progress, linked.Token);

                if (DownloadException is not null)
                    throw DownloadException;

                Directory.CreateDirectory(request.OutputDirectory);
                var ext = request.FormatSelector.StartsWith("30032", StringComparison.Ordinal) ? "mp4" : "mp4";
                var path = Path.Combine(request.OutputDirectory, "video." + ext);
                await File.WriteAllBytesAsync(path, new byte[2048], ct);
                progress?.Report(new DownloadProgress
                {
                    TaskId = request.TaskId, Phase = "下载完成", DownloadedBytes = 2048, TotalBytes = 2048, SpeedBps = 1024, EtaSeconds = 0, Percent = 100
                });
                return new DownloadResult { FilePath = path, SizeBytes = 2048 };
            }
            finally
            {
                _activeCts = null;
                _snapshot = new DownloadStatusSnapshot { TaskId = request.TaskId, IsDownloading = false, Phase = "完成" };
            }
        }

        public void CancelDownload()
        {
            CancelCalls++;
            try { _activeCts?.Cancel(); } catch { /* 已释放 */ }
        }
        public DownloadStatusSnapshot GetDownloadStatus() => _snapshot;
    }

    internal sealed class FakeAnalyzer : IMediaAnalyzer
    {
        public Func<string, MediaInfo>? Handler;
        public int ProbeCalls;

        public Task<MediaInfo> ProbeAsync(string filePath, CancellationToken ct = default)
        {
            ProbeCalls++;
            if (Handler is not null) return Task.FromResult(Handler(filePath));
            return Task.FromResult(new MediaInfo
            {
                FilePath = filePath,
                DurationMs = 60_000,
                VideoCodec = "h264",
                AudioCodec = "aac",
                Width = 1920,
                Height = 1080,
                AvgFps = 30,
                NominalFps = 30,
                FileSizeBytes = File.Exists(filePath) ? new FileInfo(filePath).Length : 0
            });
        }

        public Task<MediaAnalysis> AnalyzeAsync(string filePath, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    internal sealed class Env : IAsyncDisposable
    {
        public required TestWorkspace Ws { get; init; }
        public required SqliteOnlineTaskStore Store { get; init; }
        public required MediaCacheService Cache { get; init; }
        public required MediaQueueService Queue { get; init; }
        public required MediaDownloadService Service { get; init; }
        public required FakeResolver Resolver { get; init; }
        public required FakeAnalyzer Analyzer { get; init; }
        public List<DownloadTask> Events { get; } = new();

        public static async Task<Env> CreateAsync(FakeResolver? resolver = null, FakeAnalyzer? analyzer = null)
        {
            var ws = await TestWorkspace.CreateAsync();
            var store = new SqliteOnlineTaskStore(ws.Paths.DatabasePath);
            await store.InitializeAsync();
            var cache = new MediaCacheService(ws.Paths, store, ws.Repo, ws.Logger);
            var res = resolver ?? new FakeResolver();
            var ana = analyzer ?? new FakeAnalyzer();
            var service = new MediaDownloadService(store, res, ana, cache, ws.Repo, new SettingsService(ws.Repo), ws.Logger);
            var env = new Env
            {
                Ws = ws, Store = store, Cache = cache, Resolver = res, Analyzer = ana, Service = service,
                Queue = new MediaQueueService(store, ws.Repo, ana, ws.Logger)
            };
            service.TaskChanged += t => env.Events.Add(t);
            return env;
        }

        public async ValueTask DisposeAsync() => await Ws.DisposeAsync();
    }

    private const string BiliUrl = "https://www.bilibili.com/video/BV1GJ411x7h7";

    [Fact]
    public async Task AddAndDownload_CreatesUnifiedOnlineVideo()
    {
        await using var env = await Env.CreateAsync();

        var added = await env.Service.AddUrlAsync($"分享文案 {BiliUrl} 复制打开");
        Assert.True(added.IsNew);
        Assert.False(added.CacheHit);
        Assert.Equal(DownloadStatus.Ready, added.Task.Status);
        Assert.Equal(2, added.Task.Formats.Count);
        Assert.StartsWith("30080", added.Task.FormatSelector);
        Assert.Equal(OnlinePlatform.Bilibili, added.Task.Platform);
        Assert.True(added.Task.InQueue);

        var stored = await env.Store.GetTaskAsync(added.Task.Id);
        Assert.NotNull(stored);
        Assert.Single(await env.Store.GetTasksAsync());

        var done = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.NotNull(done);
        Assert.Equal(DownloadStatus.Completed, done!.Status);
        Assert.Equal(100, done.ProgressPercent);
        Assert.True(File.Exists(done.FilePath));
        Assert.Equal(2048, done.FileSizeBytes);
        Assert.NotNull(done.SourceVideoId);
        Assert.Contains(env.Events, e => e.Status == DownloadStatus.Completed);

        // 下载成功 → 自动创建统一本地媒体任务（source = online），本地来源列表不受影响
        var onlineVideos = await env.Ws.Repo.GetVideosAsync(VideoSource.Online);
        var video = Assert.Single(onlineVideos);
        Assert.Equal(done.SourceVideoId, video.Id);
        Assert.Equal(VideoSource.Online, video.Source);
        Assert.Equal("bilibili", video.Platform);
        Assert.Equal(done.Id, video.OnlineTaskId);
        Assert.Equal(60_000, video.DurationMs);
        Assert.Equal(1920, video.Width);
        Assert.Equal("h264", video.VideoCodec);
        Assert.Equal("aac", video.AudioCodec);
        Assert.Equal(VideoStatus.Pending, video.Status);
        Assert.Equal(Path.GetFullPath(done.FilePath!), video.FilePath);
        Assert.Equal("测试在线视频.mp4", Path.GetFileName(done.FilePath));
        Assert.Equal("测试在线视频", video.BaseName);
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Local));

        // 持久化状态正确
        var persisted = await env.Store.GetTaskAsync(done.Id);
        Assert.Equal(DownloadStatus.Completed, persisted!.Status);
        Assert.Equal(done.FilePath, persisted.FilePath);
        Assert.Equal(done.SourceVideoId, persisted.SourceVideoId);
    }

    [Fact]
    public async Task DuplicateInQueue_ReturnsAlreadyInQueue_WithoutDuplicating()
    {
        await using var env = await Env.CreateAsync();
        var first = await env.Service.AddUrlAsync(BiliUrl);
        var second = await env.Service.AddUrlAsync(BiliUrl);
        Assert.True(second.AlreadyInQueue);
        Assert.False(second.IsNew);
        Assert.Equal(first.Task.Id, second.Task.Id);
        Assert.Single(await env.Store.GetTasksAsync());
    }

    [Fact]
    public async Task CompletedCache_IsReused_WithoutDownloadingAgain_AndCanRequeue()
    {
        await using var env = await Env.CreateAsync();
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var done = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(1, env.Resolver.DownloadCalls);
        var videoCountBefore = (await env.Ws.Repo.GetVideosAsync(VideoSource.Online)).Count;

        // 移出队列：已完成任务的缓存文件与缓存记录保留
        await env.Service.RemoveAsync(done!.Id);
        var afterRemove = await env.Store.GetTaskAsync(done.Id);
        Assert.False(afterRemove!.InQueue);
        Assert.Equal(DownloadStatus.Completed, afterRemove.Status);
        Assert.True(File.Exists(done.FilePath));

        // 再次添加同一链接：命中缓存，不重复下载
        var again = await env.Service.AddUrlAsync(BiliUrl);
        Assert.True(again.CacheHit);
        Assert.False(again.IsNew);
        Assert.Equal(done.Id, again.Task.Id);
        Assert.True(again.Task.InQueue);
        Assert.Equal(DownloadStatus.Completed, again.Task.Status);
        Assert.Equal(1, env.Resolver.DownloadCalls);

        // 复用同一素材记录，不产生重复视频
        var videos = await env.Ws.Repo.GetVideosAsync(VideoSource.Online);
        Assert.Equal(videoCountBefore, videos.Count);
        Assert.Single(videos);
    }

    [Fact]
    public async Task FailedDownload_UsesFriendlyMessage_AndCreatesNoVideo()
    {
        var resolver = new FakeResolver
        {
            DownloadException = new OnlineMediaException(OnlineErrorKind.LoginRequired, "需要登录后才能下载。请在设置中配置 Cookie。", "ERROR: Sign in to confirm you're not a bot")
        };
        await using var env = await Env.CreateAsync(resolver);

        var added = await env.Service.AddUrlAsync(BiliUrl);
        var result = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Failed, result!.Status);
        Assert.Equal("需要登录后才能下载。请在设置中配置 Cookie。", result.ErrorMessage);
        Assert.Contains("Sign in", result.ErrorDetail);
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Local));

        var stored = await env.Store.GetTaskAsync(result.Id);
        Assert.Equal(DownloadStatus.Failed, stored!.Status);
        Assert.Equal(result.ErrorMessage, stored.ErrorMessage);

        // 失败后可重试；重试成功才创建素材记录
        resolver.DownloadException = null;
        var retried = await env.Service.RetryAsync(result.Id);
        Assert.Equal(DownloadStatus.Completed, retried!.Status);
        Assert.Single(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
    }

    [Fact]
    public async Task UnknownDownloadError_IsMappedToReadableMessage()
    {
        var resolver = new FakeResolver { DownloadException = new InvalidOperationException("ERROR: [Errno 28] No space left on device") };
        await using var env = await Env.CreateAsync(resolver);
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var result = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Failed, result!.Status);
        Assert.Contains("磁盘空间不足", result.ErrorMessage);
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
    }

    [Fact]
    public async Task ProbeFailure_FailsDownload_DeletesFile_NoVideoRecord()
    {
        var analyzer = new FakeAnalyzer { Handler = _ => throw new InvalidOperationException("ffprobe failed") };
        await using var env = await Env.CreateAsync(analyzer: analyzer);
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var result = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Failed, result!.Status);
        Assert.Contains("FFprobe", result.ErrorMessage);
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
        var dir = env.Cache.GetTaskDirectory(result.Id);
        Assert.Empty(Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>());
    }

    [Fact]
    public async Task EmptyProbeResult_IsTreatedAsFailure()
    {
        var analyzer = new FakeAnalyzer { Handler = path => new MediaInfo { FilePath = path } };
        await using var env = await Env.CreateAsync(analyzer: analyzer);
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var result = await env.Service.DownloadTaskAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Failed, result!.Status);
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
    }

    [Fact]
    public async Task CancelDownload_MarksCancelled_KeepsPartFile_CanResume()
    {
        var resolver = new FakeResolver();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        resolver.DownloadStarted = started;
        resolver.DownloadHandler = async (request, progress, ct) =>
        {
            Directory.CreateDirectory(request.OutputDirectory);
            var part = Path.Combine(request.OutputDirectory, "video.mp4.part");
            await File.WriteAllBytesAsync(part, new byte[1024], ct);
            var tcs = new TaskCompletionSource<DownloadResult>();
            using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
            _ = Task.Run(async () =>
            {
                await Task.Delay(50, CancellationToken.None);
                progress?.Report(new DownloadProgress { TaskId = request.TaskId, Phase = "正在下载", DownloadedBytes = 512, TotalBytes = 2048, SpeedBps = 512, EtaSeconds = 3, Percent = 25 });
            });
            var result = await tcs.Task;
            return result;
        };

        await using var env = await Env.CreateAsync(resolver);
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var download = env.Service.DownloadTaskAsync(added.Task.Id);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(env.Service.IsDownloading);
        Assert.Equal(added.Task.Id, env.Service.CurrentTaskId);

        env.Service.CancelCurrentDownload();
        var result = await download.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DownloadStatus.Cancelled, result!.Status);
        Assert.Contains("取消", result.Phase);
        Assert.False(env.Service.IsDownloading);
        Assert.Null(env.Service.CurrentTaskId);
        Assert.True(File.Exists(Path.Combine(env.Cache.GetTaskDirectory(added.Task.Id), "video.mp4.part")));
        Assert.Empty(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));

        // 重试（断点续传）：handler 改为直接成功
        resolver.DownloadHandler = null;
        var resumed = await env.Service.RetryAsync(added.Task.Id);
        Assert.Equal(DownloadStatus.Completed, resumed!.Status);
    }

    [Fact]
    public async Task Recover_FixesInterruptedAndMissingCache_ButKeepsValidCompleted()
    {
        await using var env = await Env.CreateAsync();
        var interrupted = await env.Service.AddUrlAsync(BiliUrl);
        var interruptedTask = await env.Store.GetTaskAsync(interrupted.Task.Id);
        interruptedTask!.Status = DownloadStatus.Downloading;
        await env.Store.UpdateAsync(interruptedTask);

        var good = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1xx411c7mD");
        var goodDone = await env.Service.DownloadTaskAsync(good.Task.Id);

        // 另造一个已完成但文件被删的任务
        var missing = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1yy411c7mE");
        var missingDone = await env.Service.DownloadTaskAsync(missing.Task.Id);
        File.Delete(missingDone!.FilePath!);

        var affected = await env.Service.RecoverAsync();
        Assert.True(affected >= 2);

        var recoveredInterrupted = await env.Store.GetTaskAsync(interrupted.Task.Id);
        Assert.Equal(DownloadStatus.Failed, recoveredInterrupted!.Status);
        Assert.Contains("中断", recoveredInterrupted.ErrorMessage);

        var recoveredMissing = await env.Store.GetTaskAsync(missing.Task.Id);
        Assert.Equal(DownloadStatus.Failed, recoveredMissing!.Status);
        Assert.Null(recoveredMissing.FilePath);
        Assert.Contains("缓存文件", recoveredMissing.ErrorMessage);

        var stillGood = await env.Store.GetTaskAsync(good.Task.Id);
        Assert.Equal(DownloadStatus.Completed, stillGood!.Status);
        Assert.Equal(goodDone!.FilePath, stillGood.FilePath);
    }

    [Fact]
    public async Task SetFormat_UpdatesSelector_ButRejectsCompletedTask()
    {
        await using var env = await Env.CreateAsync();
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var task = await env.Store.GetTaskAsync(added.Task.Id);

        var updated = await env.Service.SetFormatAsync(task!.Id, task.Formats[1]);
        Assert.StartsWith("30032", updated!.FormatSelector);
        Assert.Equal("720p · 30fps · H.264 · AAC · MP4 · 约 30 MB", updated.FormatLabel);
        Assert.Equal(1280, updated.VideoWidth);
        Assert.Equal(30_000_000, updated.EstimatedSizeBytes);

        await env.Service.DownloadTaskAsync(task.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Service.SetFormatAsync(task.Id, task.Formats[0]));
    }

    [Fact]
    public async Task BuildOnlineCutVideos_FollowsQueueOrder_AndKeepsExistingFields()
    {
        var resolver = new FakeResolver();
        await using var env = await Env.CreateAsync(resolver);

        var a = await env.Service.AddUrlAsync(BiliUrl);
        resolver.RemoteIdOverride = "vidB";
        resolver.Title = "第二个视频";
        var b = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1xx411c7mD");

        await env.Service.DownloadTaskAsync(b.Task.Id);
        await env.Service.DownloadTaskAsync(a.Task.Id);

        var list = await env.Service.DownloadTaskAsync(a.Task.Id); // already completed, no-op
        var videos = await env.Queue.BuildOnlineCutVideosAsync();
        Assert.Equal(2, videos.Count);
        Assert.Equal(a.Task.Id, videos[0].OnlineTaskId);
        Assert.Equal(b.Task.Id, videos[1].OnlineTaskId);
        Assert.Equal(0, videos[0].SortIndex);
        Assert.Equal(1, videos[1].SortIndex);
        Assert.All(videos, v => Assert.Equal(VideoSource.Online, v.Source));

        // 粗剪过程中写入的进度/片段不会被再次构建队列覆盖
        videos[0].PlaybackPositionMs = 12345;
        videos[0].Status = VideoStatus.InProgress;
        await env.Ws.Repo.UpdateVideoAsync(videos[0]);

        var rebuilt = await env.Queue.BuildOnlineCutVideosAsync();
        Assert.Equal(2, rebuilt.Count);
        Assert.Equal(12345, rebuilt[0].PlaybackPositionMs);
        Assert.Equal(VideoStatus.InProgress, rebuilt[0].Status);
        Assert.Single(await env.Ws.Repo.GetVideosAsync(VideoSource.Online), v => v.Id == videos[0].Id);
    }

    [Fact]
    public async Task BuildOnlineCutVideos_SkipsUnfinishedAndMissingFiles()
    {
        var resolver = new FakeResolver();
        await using var env = await Env.CreateAsync(resolver);
        var pending = await env.Service.AddUrlAsync(BiliUrl);
        var completed = await env.Service.AddUrlAsync("https://www.bilibili.com/video/BV1xx411c7mD");
        await env.Service.DownloadTaskAsync(completed.Task.Id);

        var videos = await env.Queue.BuildOnlineCutVideosAsync();
        var only = Assert.Single(videos);
        Assert.Equal(completed.Task.Id, only.OnlineTaskId);
        Assert.NotEqual(pending.Task.Id, only.OnlineTaskId);
    }

    [Fact]
    public async Task CacheCleanup_KeepsFilesReferencedByOnlineCutProject()
    {
        await using var env = await Env.CreateAsync();
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var done = await env.Service.DownloadTaskAsync(added.Task.Id);
        var video = Assert.Single(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
        video.PlaybackPositionMs = 5000;
        await env.Ws.Repo.UpdateVideoAsync(video);

        await env.Service.RemoveAsync(done!.Id);
        Assert.False((await env.Store.GetTaskAsync(done.Id))!.InQueue);

        // 缓存文件仍被在线粗剪项目引用：清理未使用缓存不得删除
        var first = await env.Cache.CleanupUnusedAsync();
        Assert.True(File.Exists(done.FilePath));
        Assert.Equal(0, first.DeletedFiles);
        var taskStillThere = await env.Store.GetTaskAsync(done.Id);
        Assert.NotNull(taskStillThere);

        // 删除在线视频（项目不再引用）后，缓存才会被清理
        await env.Ws.Repo.DeleteVideosAsync(new[] { video.Id });
        var second = await env.Cache.CleanupUnusedAsync();
        Assert.False(File.Exists(done.FilePath));
        Assert.True(second.DeletedFiles >= 1);
        Assert.True(second.FreedBytes >= 2048);
        Assert.True(second.DeletedTasks >= 1);
        Assert.Null(await env.Store.GetTaskAsync(done.Id));
    }

    [Fact]
    public async Task CacheLimit_EnforcesOnUnusedOnly_NeverOnQueueOrReferenced()
    {
        await using var env = await Env.CreateAsync();
        var added = await env.Service.AddUrlAsync(BiliUrl);
        var done = await env.Service.DownloadTaskAsync(added.Task.Id);

        // 队列中的未完成/已完成文件受保护
        var protectedPath = done!.FilePath!;

        // 构造两个未使用缓存：移出队列且删除引用
        var video = Assert.Single(await env.Ws.Repo.GetVideosAsync(VideoSource.Online));
        await env.Service.RemoveAsync(done.Id);
        await env.Ws.Repo.DeleteVideosAsync(new[] { video.Id });

        // 此时 done 的文件是未使用缓存，此外再放一个更旧的垃圾缓存目录
        var junkDir = Path.Combine(env.Cache.DownloadsDirectory, "junk-task");
        Directory.CreateDirectory(junkDir);
        var junkFile = Path.Combine(junkDir, "big.bin");
        await File.WriteAllBytesAsync(junkFile, new byte[8192]);
        File.SetLastWriteTimeUtc(junkFile, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(protectedPath, DateTime.UtcNow.AddMinutes(-1));

        var usage = await env.Cache.GetUsageAsync();
        Assert.True(usage.UnusedBytes >= 8192 + 2048);

        var result = await env.Cache.EnforceLimitAsync(4096);
        Assert.False(File.Exists(junkFile));
        Assert.True(result.FreedBytes >= 8192);
        Assert.True(result.DeletedFiles >= 1);
        // 未超出限制前不会把剩下的已引用文件删掉；此处只剩 referenced 文件《2KB》以内则保留
        var remaining = await env.Cache.GetUsageAsync();
        Assert.True(remaining.TotalBytes <= 4096 + 4096, $"剩余 {remaining.TotalBytes} 字节，不应超限太多");

        // 再验证：仍被引用的文件即使体积超限也绝不被删除
        var secondAdded = await env.Service.AddUrlAsync(BiliUrl);
        var secondDone = await env.Service.DownloadTaskAsync(secondAdded.Task.Id);
        await env.Service.RemoveAsync(secondDone!.Id); // 缓存记录仍在，且视频引用仍存在
        Assert.True(File.Exists(secondDone.FilePath));
        await env.Cache.EnforceLimitAsync(1);
        Assert.True(File.Exists(secondDone.FilePath), "仍被在线项目引用的缓存文件不得被容量清理删除");
    }

    [Fact]
    public async Task UnsupportedUrl_ThrowsFriendlyError_WithoutCallingResolver()
    {
        await using var env = await Env.CreateAsync();
        var ex = await Assert.ThrowsAsync<OnlineMediaException>(() => env.Service.AddUrlAsync("https://vimeo.com/12345"));
        Assert.Equal(OnlineErrorKind.UnsupportedPlatform, ex.Kind);
        Assert.Contains("暂不支持该平台", ex.Message);
        Assert.Equal(0, env.Resolver.InfoCalls);

        var invalid = await Assert.ThrowsAsync<OnlineMediaException>(() => env.Service.AddUrlAsync("随便写点什么"));
        Assert.Equal(OnlineErrorKind.InvalidUrl, invalid.Kind);
        Assert.Equal(0, env.Resolver.InfoCalls);
    }

}
