namespace QuickCut.Core.Services;

public static class TimeFormatter
{
    /// <summary>格式化为 HH:MM:SS.mmm，毫秒精度。</summary>
    public static string Format(long milliseconds)
    {
        if (milliseconds < 0) milliseconds = 0;
        long hours = milliseconds / 3_600_000;
        long minutes = milliseconds % 3_600_000 / 60_000;
        long seconds = milliseconds % 60_000 / 1000;
        long ms = milliseconds % 1000;
        return $"{hours:00}:{minutes:00}:{seconds:00}.{ms:000}";
    }

    /// <summary>紧凑格式 MM:SS.mmm（用于时间轴标签，超过 1 小时仍显示 HH:MM:SS.mmm）。</summary>
    public static string FormatCompact(long milliseconds)
    {
        if (milliseconds < 0) milliseconds = 0;
        long hours = milliseconds / 3_600_000;
        long minutes = milliseconds % 3_600_000 / 60_000;
        long seconds = milliseconds % 60_000 / 1000;
        long ms = milliseconds % 1000;
        return hours > 0
            ? $"{hours:00}:{minutes:00}:{seconds:00}.{ms:000}"
            : $"{minutes:00}:{seconds:00}.{ms:000}";
    }

    public static string FormatDurationText(long milliseconds)
    {
        if (milliseconds < 0) milliseconds = 0;
        double seconds = milliseconds / 1000.0;
        if (seconds < 60) return $"{seconds:0.000} 秒";
        long totalSeconds = (long)Math.Floor(seconds);
        long minutes = totalSeconds / 60;
        long secs = totalSeconds % 60;
        long ms = milliseconds % 1000;
        return $"{minutes} 分 {secs:00}.{ms:000} 秒";
    }

    public static string FormatDelta(long deltaMs)
    {
        if (deltaMs == 0) return "0 ms";
        return deltaMs > 0 ? $"+{deltaMs} ms" : $"{deltaMs} ms";
    }
}
