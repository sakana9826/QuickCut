using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.Tests;

public class CoreLogicTests
{
    [Fact]
    public void NaturalSort_OrdersNumbersByValue()
    {
        var files = new[] { "10.mp4", "2.mp4", "1.mp4", "11.mp4", "3.mp4" };
        var sorted = files.OrderBy(f => f, NaturalStringComparer.Instance).ToArray();
        Assert.Equal(new[] { "1.mp4", "2.mp4", "3.mp4", "10.mp4", "11.mp4" }, sorted);
    }

    [Fact]
    public void NaturalSort_HandlesChinesePrefixesAndLeadingZeros()
    {
        var files = new[] { "10_夜景.mp4", "2_葛仙村.mp4", "1_重庆.mp4", "01_开始.mp4", "3_山城.mov" };
        var sorted = files.OrderBy(f => f, NaturalStringComparer.Instance).ToArray();
        // 数字相等时，前导零更少的排在前面
        Assert.Equal(new[] { "1_重庆.mp4", "01_开始.mp4", "2_葛仙村.mp4", "3_山城.mov", "10_夜景.mp4" }, sorted);
    }

    [Fact]
    public void FileName_BuildsExpectedPattern()
    {
        var name = FileNameService.BuildClipFileName("重庆旅游", new[] { "Aload", "风景" }, 1, ".mp4");
        Assert.Equal("重庆旅游_Aload_风景_001.mp4", name);
        var name2 = FileNameService.BuildClipFileName("重庆旅游", new[] { "Bload", "室外" }, 2, "MP4");
        Assert.Equal("重庆旅游_Bload_室外_002.mp4", name2);
    }

    [Fact]
    public void FileName_NoTags_FallsBackToSourceAndNumber()
    {
        Assert.Equal("重庆旅游_003.mp4", FileNameService.BuildClipFileName("重庆旅游", Array.Empty<string>(), 3, ".mp4"));
        // 非法字符被过滤，剩下的合法字符保留；纯非法字符/空白的标签被跳过
        Assert.Equal("重庆旅游_AB_012.mkv", FileNameService.BuildClipFileName("重庆旅游", new[] { "A/B", "  ", "???" }, 12, ".mkv"));
    }

    [Theory]
    [InlineData("A/B:C*D?E\"F<G>H|I", "ABCDEFGHI")]
    [InlineData("  重庆  \t 旅游. . ", "重庆 旅游")]
    [InlineData("CON", "_CON")]
    [InlineData("aux.txt", "_aux.txt")]
    [InlineData("???", "未命名")]
    public void FileName_SanitizesInvalidCharactersAndReservedNames(string input, string expected)
    {
        Assert.Equal(expected, FileNameService.SanitizeComponent(input));
    }

    [Fact]
    public void FileName_ResolvesConflictsWithIncrementingSuffix()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "重庆旅游_Aload_风景_001.mp4" };
        var first = FileNameService.ResolveUniqueClipName("重庆旅游", new[] { "Aload", "风景" }, 1, ".mp4", taken.Contains);
        Assert.True(first.ConflictResolved);
        Assert.Equal("重庆旅游_Aload_风景_001_2.mp4", first.FileName);
        Assert.Equal("重庆旅游_Aload_风景_001.mp4", first.OriginalFileName);

        taken.Add(first.FileName);
        var second = FileNameService.ResolveUniqueClipName("重庆旅游", new[] { "Aload", "风景" }, 1, ".mp4", taken.Contains);
        Assert.Equal("重庆旅游_Aload_风景_001_3.mp4", second.FileName);
    }

    [Fact]
    public void FileName_NoConflict_ReturnsRuleName()
    {
        var r = FileNameService.ResolveUniqueClipName("重庆旅游", new[] { "美食" }, 3, ".mp4", _ => false);
        Assert.False(r.ConflictResolved);
        Assert.Equal("重庆旅游_美食_003.mp4", r.FileName);
        Assert.Equal(1, r.SuffixNumber);
    }

    [Fact]
    public void KeyframePlanner_SnapsOutwardToKeyframes()
    {
        var keys = new long[] { 0, 2000, 4000, 6000, 8000, 10000, 12000 };
        var plan = KeyframeExportPlanner.Plan(1200, 5200, keys, 12000);
        Assert.Equal(0, plan.ActualStartMs);
        Assert.Equal(6000, plan.ActualEndMs);
        Assert.True(plan.Snapped);
        Assert.Equal(6000, plan.ActualDurationMs);
    }

    [Fact]
    public void KeyframePlanner_ExactKeyframes_NotSnapped()
    {
        var keys = new long[] { 0, 2000, 4000, 6000 };
        var plan = KeyframeExportPlanner.Plan(2000, 4000, keys, 12000);
        Assert.Equal(2000, plan.ActualStartMs);
        Assert.Equal(4000, plan.ActualEndMs);
        Assert.False(plan.Snapped);
    }

    [Fact]
    public void KeyframePlanner_EndBeyondLastKeyframe_ExtendsToDuration()
    {
        var keys = new long[] { 0, 2000, 4000 };
        var plan = KeyframeExportPlanner.Plan(2500, 9000, keys, 10000);
        Assert.Equal(2000, plan.ActualStartMs);
        Assert.Equal(10000, plan.ActualEndMs);
    }

    [Fact]
    public void KeyframePlanner_NoKeyframes_FallsBackToRequestedRange()
    {
        var plan = KeyframeExportPlanner.Plan(1000, 5000, Array.Empty<long>(), 10000);
        Assert.Equal(0, plan.ActualStartMs); // 起始关键帧兜底为 0
        Assert.Equal(10000, plan.ActualEndMs); // 没有后续关键帧则到视频结尾
    }

    [Fact]
    public void RangeValidator_EnforcesRules()
    {
        Assert.Equal(ClipRangeError.MissingInPoint, ClipRangeValidator.Validate(null, 1000, 10000).Error);
        Assert.Equal(ClipRangeError.MissingOutPoint, ClipRangeValidator.Validate(1000, null, 10000).Error);
        Assert.Equal(ClipRangeError.OutNotAfterIn, ClipRangeValidator.Validate(2000, 2000, 10000).Error);
        Assert.Equal(ClipRangeError.OutOfBounds, ClipRangeValidator.Validate(1000, 11000, 10000).Error);
        Assert.True(ClipRangeValidator.Validate(1000, 2000, 10000).IsValid);
    }

    [Fact]
    public void Overlap_Detection()
    {
        Assert.True(KeyframeExportPlanner.RangesOverlap(0, 4000, 3500, 7000));
        Assert.False(KeyframeExportPlanner.RangesOverlap(0, 4000, 4000, 7000));
        Assert.True(KeyframeExportPlanner.RangesOverlap(0, 8000, 2000, 3000));
    }

    [Theory]
    [InlineData(0, "00:00:00.000")]
    [InlineData(3723004, "01:02:03.004")]
    [InlineData(90061001, "25:01:01.001")]
    public void TimeFormatter_FormatsWithMillisecondPrecision(long ms, string expected)
    {
        Assert.Equal(expected, TimeFormatter.Format(ms));
    }

    [Fact]
    public void FrameTimeline_BinarySearchesWork()
    {
        var frames = new long[] { 0, 17, 34, 67, 134, 200 };
        Assert.Equal(2, FrameTimeline.IndexAtOrBefore(frames, 50));
        Assert.Equal(3, FrameTimeline.IndexAtOrAfter(frames, 50));
        Assert.Equal(3, FrameTimeline.NearestIndex(frames, 60));
        Assert.Equal(2, FrameTimeline.NearestIndex(frames, 40));
        Assert.Equal(0, FrameTimeline.IndexAtOrBefore(frames, -1) + 1);
        Assert.Equal(5, FrameTimeline.NearestIndex(frames, 9999));
    }

    [Fact]
    public void PathSafety_BlocksDangerousOutputLocations()
    {
        Assert.False(PathSafety.ValidateInputOutput(@"D:\Videos", @"D:\Videos").IsValid);
        Assert.False(PathSafety.ValidateInputOutput(@"D:\Videos", @"D:\Videos\out").IsValid);
        Assert.False(PathSafety.ValidateInputOutput(@"D:\Videos", @"D:\Videos\Out\Nested").IsValid);
        Assert.False(PathSafety.ValidateInputOutput(@"D:\Videos", @"").IsValid);
        Assert.True(PathSafety.ValidateInputOutput(@"D:\Videos", @"D:\QuickCut_Output").IsValid);
        // 输出是输入的父目录：不会污染扫描，允许
        Assert.True(PathSafety.ValidateInputOutput(@"D:\Videos\raw", @"D:\Videos").IsValid);
    }
}
