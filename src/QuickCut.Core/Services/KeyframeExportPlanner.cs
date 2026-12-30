using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

/// <summary>
/// 流复制（Stream Copy）的关键帧规划：
/// 入点向外对齐到“不晚于入点的最近关键帧”，出点向外对齐到“不早于出点的最近关键帧”，
/// 保证用户标记的内容完整保留；实际导出范围会如实展示，不假装帧精确。
/// </summary>
public static class KeyframeExportPlanner
{
    public static KeyframePlan Plan(long requestedStartMs, long requestedEndMs, IReadOnlyList<long> keyframesMs, long durationMs)
    {
        if (durationMs <= 0 || requestedEndMs <= requestedStartMs)
        {
            return new KeyframePlan
            {
                RequestedStartMs = requestedStartMs,
                RequestedEndMs = requestedEndMs,
                ActualStartMs = requestedStartMs,
                ActualEndMs = requestedEndMs
            };
        }

        long reqStart = Math.Clamp(requestedStartMs, 0, durationMs);
        long reqEnd = Math.Clamp(requestedEndMs, 0, durationMs);

        var keys = (keyframesMs ?? Array.Empty<long>())
            .Where(k => k >= 0 && k <= durationMs)
            .Distinct()
            .OrderBy(k => k)
            .ToList();

        long actualStart = 0;
        foreach (var key in keys)
        {
            if (key <= reqStart) actualStart = key;
            else break;
        }

        long actualEnd = durationMs;
        foreach (var key in keys)
        {
            if (key >= reqEnd)
            {
                actualEnd = key;
                break;
            }
        }

        if (actualEnd <= actualStart)
        {
            // 理论上有效范围不会走到这里；保底避免生成零长度范围
            actualEnd = Math.Min(durationMs, Math.Max(actualStart + 1, reqEnd));
        }

        return new KeyframePlan
        {
            RequestedStartMs = reqStart,
            RequestedEndMs = reqEnd,
            ActualStartMs = Math.Clamp(actualStart, 0, durationMs),
            ActualEndMs = Math.Clamp(actualEnd, 0, durationMs)
        };
    }

    public static bool RangesOverlap(long aStart, long aEnd, long bStart, long bEnd) =>
        aStart < bEnd && bStart < aEnd;
}

/// <summary>
/// 音频片段截取范围规划：音频没有关键帧概念，范围直接取请求区间（夹在 [0, 时长] 内）。
/// 实际截取精度受音频编码帧长度限制（如 AAC 1024 采样/帧，约 21–23ms），导出说明中会如实提示。
/// </summary>
public static class AudioClipPlanner
{
    public static KeyframePlan Plan(long requestedStartMs, long requestedEndMs, long durationMs)
    {
        if (durationMs <= 0 || requestedEndMs <= requestedStartMs)
        {
            return new KeyframePlan
            {
                RequestedStartMs = requestedStartMs,
                RequestedEndMs = requestedEndMs,
                ActualStartMs = Math.Max(0, requestedStartMs),
                ActualEndMs = Math.Max(requestedStartMs, requestedEndMs)
            };
        }
        long start = Math.Clamp(requestedStartMs, 0, durationMs);
        long end = Math.Clamp(requestedEndMs, 0, durationMs);
        if (end <= start) end = Math.Min(durationMs, start + 1);
        return new KeyframePlan
        {
            RequestedStartMs = start,
            RequestedEndMs = end,
            ActualStartMs = start,
            ActualEndMs = end
        };
    }
}

/// <summary>基于真实帧时间戳表（ffprobe 帧/包时间戳）的定位工具，支持变帧率。</summary>
public static class FrameTimeline
{
    /// <summary>返回不晚于 timeMs 的最后一帧索引；若早于第一帧返回 -1。</summary>
    public static int IndexAtOrBefore(IReadOnlyList<long> frames, long timeMs)
    {
        if (frames.Count == 0) return -1;
        int lo = 0, hi = frames.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (frames[mid] <= timeMs)
            {
                ans = mid;
                lo = mid + 1;
            }
            else hi = mid - 1;
        }
        return ans;
    }

    public static int IndexAtOrAfter(IReadOnlyList<long> frames, long timeMs)
    {
        if (frames.Count == 0) return -1;
        int lo = 0, hi = frames.Count - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (frames[mid] >= timeMs)
            {
                ans = mid;
                hi = mid - 1;
            }
            else lo = mid + 1;
        }
        return ans;
    }

    /// <summary>返回与 timeMs 最接近的一帧索引（等距时取较前的一帧）。</summary>
    public static int NearestIndex(IReadOnlyList<long> frames, long timeMs)
    {
        if (frames.Count == 0) return -1;
        int before = IndexAtOrBefore(frames, timeMs);
        if (before < 0) return 0;
        if (before >= frames.Count - 1) return frames.Count - 1;
        long d1 = timeMs - frames[before];
        long d2 = frames[before + 1] - timeMs;
        return d2 < d1 ? before + 1 : before;
    }

    public static long GetTimestamp(IReadOnlyList<long> frames, int index)
    {
        if (frames.Count == 0) return 0;
        return frames[Math.Clamp(index, 0, frames.Count - 1)];
    }
}
