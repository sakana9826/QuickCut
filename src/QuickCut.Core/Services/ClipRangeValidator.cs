namespace QuickCut.Core.Services;

public enum ClipRangeError
{
    None = 0,
    MissingInPoint,
    MissingOutPoint,
    OutNotAfterIn,
    OutOfBounds,
    NonPositiveDuration
}

public sealed record ClipRangeValidationResult(bool IsValid, ClipRangeError Error, string Message);

public static class ClipRangeValidator
{
    public static ClipRangeValidationResult Validate(long? inPointMs, long? outPointMs, long durationMs)
    {
        if (inPointMs is null)
            return new(false, ClipRangeError.MissingInPoint, "还没有入点：先按 I 标记起点。");
        if (outPointMs is null)
            return new(false, ClipRangeError.MissingOutPoint, "还没有出点：先按 O 标记终点。");

        long start = inPointMs.Value;
        long end = outPointMs.Value;

        if (durationMs <= 0)
            return new(false, ClipRangeError.OutOfBounds, "视频时长无效，无法创建片段。");
        if (start < 0 || end < 0 || start > durationMs || end > durationMs)
            return new(false, ClipRangeError.OutOfBounds, "入点或出点超出了原视频的有效范围。");
        if (end <= start)
            return new(false, ClipRangeError.OutNotAfterIn, "出点必须晚于入点。");
        if (end - start <= 0)
            return new(false, ClipRangeError.NonPositiveDuration, "片段时长必须大于零。");

        return new(true, ClipRangeError.None, "");
    }

    /// <summary>先按 I 且这条时间线还没有出点时，出点自动放在视频最后。</summary>
    public static long? ResolveAutoOutPoint(long? existingOutMs, long inMs, long durationMs)
        => existingOutMs ?? (durationMs > inMs ? durationMs : null);

    /// <summary>先按 O 且这条时间线还没有入点时，入点自动放在最前面（0）。</summary>
    public static long? ResolveAutoInPoint(long? existingInMs, long outMs)
        => existingInMs ?? (outMs > 0 ? 0L : null);
}
