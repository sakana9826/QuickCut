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
}
