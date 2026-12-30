namespace QuickCut.Core.Models;

public sealed class MediaInfo
{
    public string FilePath { get; set; } = "";
    public long DurationMs { get; set; }
    public string VideoCodec { get; set; } = "";
    public string? AudioCodec { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double AvgFps { get; set; }
    public double NominalFps { get; set; }
    public bool IsVfr { get; set; }
    public string FormatName { get; set; } = "";
    public long FileSizeBytes { get; set; }
    public string? PixelFormat { get; set; }
    public string? VideoProfile { get; set; }
    public int AudioStreams { get; set; }
    /// <summary>是否包含视频流（纯音频文件为 false，此时 VideoCodec 为空串、Width/Height 为 0）。</summary>
    public bool HasVideo { get; set; } = true;
    public long AudioBitRateBps { get; set; }
    public int AudioSampleRate { get; set; }
    public int AudioChannels { get; set; }
    public bool HasAudio => AudioStreams > 0 && !string.IsNullOrWhiteSpace(AudioCodec);
    public bool IsAudioOnly => !HasVideo;
}

public sealed class MediaAnalysis
{
    public MediaInfo Info { get; set; } = new();
    public IReadOnlyList<long> FrameTimestampsMs { get; set; } = Array.Empty<long>();
    public IReadOnlyList<long> KeyframesMs { get; set; } = Array.Empty<long>();
    /// <summary>
    /// 每个关键帧（毫秒时间戳）在解码顺序中紧跟其后、但显示时间早于该关键帧的前导 B 帧数量。
    /// 开放 GOP / 分层 B 帧（如 x265 默认输出）在 -ss 关键帧后会产生负时间戳的前导帧；
    /// 用帧数截取时需要把这部分额外计入，才能保证可显示帧数完整。
    /// </summary>
    public IReadOnlyDictionary<long, int> KeyframeLeadingFrames { get; set; } = new Dictionary<long, int>();
}

public sealed class KeyframePlan
{
    public long RequestedStartMs { get; init; }
    public long RequestedEndMs { get; init; }
    public long ActualStartMs { get; init; }
    public long ActualEndMs { get; init; }

    public bool Snapped => ActualStartMs != RequestedStartMs || ActualEndMs != RequestedEndMs;
    public long StartDeltaMs => ActualStartMs - RequestedStartMs;
    public long EndDeltaMs => ActualEndMs - RequestedEndMs;
    public long ActualDurationMs => Math.Max(0, ActualEndMs - ActualStartMs);
}

public sealed class MediaProbeException : Exception
{
    public MediaProbeException(string message, Exception? inner = null) : base(message, inner) { }
}
