using QuickCut.Core.Models;

namespace QuickCut.Tests;

public class MediaAnalyzerTests
{
    [Fact]
    public async Task H264_Mp4_IsAnalyzedCorrectly()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var a = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("1_重庆旅游.mp4"));
        Assert.Equal("h264", a.Info.VideoCodec);
        Assert.Equal("aac", a.Info.AudioCodec);
        Assert.Equal(1280, a.Info.Width);
        Assert.Equal(720, a.Info.Height);
        Assert.InRange(a.Info.DurationMs, 11900, 12100);
        Assert.InRange(a.Info.AvgFps, 29.9, 30.1);
        Assert.False(a.Info.IsVfr);
        Assert.True(a.Info.HasAudio);
        Assert.Contains(0, a.KeyframesMs);
        Assert.Contains(2000, a.KeyframesMs.Where(k => Math.Abs(k - 2000) <= 40));
        Assert.InRange(a.FrameTimestampsMs.Count, 355, 365);
    }

    [Fact]
    public async Task HEVC_Mp4_IsAnalyzedCorrectly()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var a = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("2_葛仙村.mp4"));
        Assert.Equal("hevc", a.Info.VideoCodec);
        Assert.Equal("aac", a.Info.AudioCodec);
        Assert.InRange(a.Info.DurationMs, 9900, 10100);
        Assert.InRange(a.Info.AvgFps, 24.9, 25.1);
        Assert.False(a.Info.IsVfr);
        Assert.InRange(a.FrameTimestampsMs.Count, 245, 255);
    }

    [Fact]
    public async Task Mov_And_Mkv_AreAnalyzedCorrectly()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var mov = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("3_山城步道.mov"));
        Assert.Equal("h264", mov.Info.VideoCodec);
        Assert.Contains("mov", mov.Info.FormatName);
        Assert.InRange(mov.Info.DurationMs, 7900, 8100);

        var mkv = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("10_夜景素材.mkv"));
        Assert.Equal("h264", mkv.Info.VideoCodec);
        Assert.Contains("matroska", mkv.Info.FormatName);
        Assert.InRange(mkv.Info.DurationMs, 8900, 9200);
        Assert.InRange(mkv.Info.AvgFps, 23.9, 24.1);
    }

    [Fact]
    public async Task NoAudio_Video_HasNoAudioStream()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var a = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("4_无音轨.mp4"));
        Assert.False(a.Info.HasAudio);
        Assert.Null(a.Info.AudioCodec);
        Assert.InRange(a.Info.DurationMs, 5900, 6100);
    }

    [Fact]
    public async Task Vfr_Video_IsDetected_FromRealFrameTimestamps()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var a = await ws.Analyzer.AnalyzeAsync(TestPaths.Media("5_变帧率.mp4"));
        Assert.True(a.Info.IsVfr);
        Assert.InRange(a.Info.DurationMs, 13900, 14400);
        Assert.InRange(a.FrameTimestampsMs.Count, 280, 370);
        var deltas = a.FrameTimestampsMs.Zip(a.FrameTimestampsMs.Skip(1), (x, y) => y - x).ToList();
        Assert.True(deltas.Max() - deltas.Min() > 20, $"VFR 帧间隔应明显不均匀：min={deltas.Min()} max={deltas.Max()}");
        Assert.InRange(a.Info.AvgFps, 18, 29);
    }

    [Fact]
    public async Task LongVideo_ProbeAndAnalysisAreFastAndComplete()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var a = await ws.Analyzer.AnalyzeAsync(TestPaths.LongMedia("6_长视频.mp4"));
        sw.Stop();
        Assert.InRange(a.Info.DurationMs, 119000, 121000);
        Assert.InRange(a.FrameTimestampsMs.Count, 3580, 3620);
        Assert.True(a.KeyframesMs.Count >= 50);
        Assert.True(sw.ElapsedMilliseconds < 30000, $"长视频分析耗时 {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task CorruptFile_ThrowsFriendlyProbeException()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var ex = await Assert.ThrowsAsync<MediaProbeException>(() => ws.Analyzer.ProbeAsync(TestPaths.BadMedia("损坏视频.mp4")));
        Assert.Contains("无法读取视频信息", ex.Message);
    }

    [Fact]
    public async Task MissingFile_ThrowsFriendlyProbeException()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var ex = await Assert.ThrowsAsync<MediaProbeException>(() => ws.Analyzer.ProbeAsync(Path.Combine(ws.Root, "nope.mp4")));
        Assert.Contains("不存在", ex.Message);
    }

    [Fact]
    public async Task ToolVersion_Detection_Works()
    {
        await using var ws = await TestWorkspace.CreateAsync();
        var result = await ws.Tools.DetectAsync("", "");
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains("N-", result.FfmpegVersion);
        Assert.True(File.Exists(result.FfmpegPath));
        Assert.True(File.Exists(result.FfprobePath));
    }
}
