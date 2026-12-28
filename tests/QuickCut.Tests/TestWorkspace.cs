using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using QuickCut.Infrastructure;
using QuickCut.Infrastructure.Data;
using QuickCut.Infrastructure.Media;
using Serilog;

namespace QuickCut.Tests;

public sealed class TestWorkspace : IAsyncDisposable
{
    public string Root { get; }
    public string OutputDir { get; }
    public AppPaths Paths { get; }
    public QuickCutRepository Repo { get; }
    public ILogger Logger { get; }
    public FfmpegTools Tools { get; }
    public FfprobeMediaAnalyzer Analyzer { get; }
    public ClipExportService ExportService { get; }
    public VideoScanner Scanner { get; } = new();
    public ProjectSyncService SyncService { get; }

    private TestWorkspace(string root)
    {
        Root = root;
        OutputDir = Path.Combine(root, "output");
        Paths = new AppPaths(Path.Combine(root, "appdata"));
        Repo = new QuickCutRepository(Paths.DatabasePath);
        Logger = new LoggerConfiguration().CreateLogger();
        Tools = new FfmpegTools(Logger);
        Tools.Configure("", "");
        Analyzer = new FfprobeMediaAnalyzer(Tools, Logger);
        ExportService = new ClipExportService(Repo, Tools, Analyzer, Logger);
        SyncService = new ProjectSyncService(Repo, Scanner);
    }

    public static async Task<TestWorkspace> CreateAsync()
    {
        Directory.CreateDirectory(TestPaths.TmpRoot);
        var root = Path.Combine(TestPaths.TmpRoot, "t_" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(root);
        var ws = new TestWorkspace(root);
        await ws.Repo.InitializeAsync();
        return ws;
    }

    public async Task<(VideoItem Video, MediaAnalysis Analysis)> ImportVideoAsync(string sourcePath, int sortIndex = 0)
    {
        var analysis = await Analyzer.AnalyzeAsync(sourcePath);
        var info = analysis.Info;
        var video = new VideoItem
        {
            Id = Guid.NewGuid().ToString("N"),
            FilePath = sourcePath,
            FileName = Path.GetFileName(sourcePath),
            BaseName = Path.GetFileNameWithoutExtension(sourcePath),
            Extension = Path.GetExtension(sourcePath).ToLowerInvariant(),
            SortIndex = sortIndex,
            DurationMs = info.DurationMs,
            VideoCodec = info.VideoCodec,
            AudioCodec = info.AudioCodec,
            Width = info.Width,
            Height = info.Height,
            AvgFps = info.AvgFps,
            NominalFps = info.NominalFps,
            IsVfr = info.IsVfr,
            FileSizeBytes = info.FileSizeBytes,
            Status = VideoStatus.InProgress
        };
        await Repo.AddVideoAsync(video);
        return (video, analysis);
    }

    public async Task<ClipItem> AddClipAsync(
        VideoItem video, MediaAnalysis analysis, int number, long startMs, long endMs, params string[] tagNames)
    {
        var allTags = (await Repo.GetTagsAsync()).ToList();
        var selected = allTags.Where(t => tagNames.Contains(t.Name, StringComparer.OrdinalIgnoreCase)).ToList();
        var includedNames = selected.Where(t => t.IncludeInFileName).Select(t => t.Name);
        var fileName = FileNameService.BuildClipFileName(video.BaseName, includedNames, number, video.Extension);
        var plan = KeyframeExportPlanner.Plan(startMs, endMs, analysis.KeyframesMs, video.DurationMs);
        var clip = new ClipItem
        {
            Id = Guid.NewGuid().ToString("N"),
            VideoId = video.Id,
            Number = number,
            StartMs = startMs,
            EndMs = endMs,
            ActualStartMs = plan.ActualStartMs,
            ActualEndMs = plan.ActualEndMs,
            FileName = fileName,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now
        };
        await Repo.AddClipAsync(clip, selected.Select(t => t.Id));
        video.NextClipNumber = Math.Max(video.NextClipNumber, number + 1);
        await Repo.UpdateVideoAsync(video);
        return (await Repo.GetClipAsync(clip.Id))!;
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Delay(50);
        for (int i = 0; i < 3; i++)
        {
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
                break;
            }
            catch
            {
                await Task.Delay(200);
            }
        }
    }
}

public sealed class InlineProgress<T> : IProgress<T>
{
    private readonly Action<T> _handler;
    public InlineProgress(Action<T> handler) => _handler = handler;
    public void Report(T value) => _handler(value);
}
