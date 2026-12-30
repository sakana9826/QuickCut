using System.Globalization;
using System.Text.Json;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Infrastructure.Processes;
using Serilog;

namespace QuickCut.Infrastructure.Media;

public sealed class FfprobeMediaAnalyzer : IMediaAnalyzer
{
    private readonly IFfmpegTools _tools;
    private readonly ILogger _logger;

    public FfprobeMediaAnalyzer(IFfmpegTools tools, ILogger logger)
    {
        _tools = tools;
        _logger = logger;
    }

    public async Task<MediaInfo> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new MediaProbeException("视频文件不存在：" + filePath);

        var ffprobe = _tools.FfprobePath;
        if (IsExplicitPath(ffprobe) && !File.Exists(ffprobe))
            throw new MediaProbeException($"找不到 FFprobe（{ffprobe}）。请到「设置」检查 FFmpeg 路径。");

        ProcessResult result;
        try
        {
            result = await ProcessRunner.RunAsync(ffprobe, new[]
            {
                "-v", "error", "-print_format", "json", "-show_format", "-show_streams", filePath
            }, TimeSpan.FromSeconds(30), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new MediaProbeException("无法运行 FFprobe：" + ex.Message, ex);
        }

        if (result.Cancelled || ct.IsCancellationRequested)
            throw new OperationCanceledException("FFprobe 探测已取消。", ct);
        if (result.TimedOut)
            throw new MediaProbeException("FFprobe 读取媒体信息超时。");
        if (result.ExitCode != 0)
            throw new MediaProbeException("无法读取视频信息：" + LastErrorLine(result.StdErr));

        try
        {
            using var doc = JsonDocument.Parse(result.StdOut);
            var root = doc.RootElement;
            if (!root.TryGetProperty("streams", out var streamsEl) || streamsEl.ValueKind != JsonValueKind.Array)
                throw new MediaProbeException("无法读取视频信息：文件中没有流信息。");

            JsonElement? video = null;
            JsonElement? audio = null;
            int audioStreams = 0;
            foreach (var s in streamsEl.EnumerateArray())
            {
                var type = GetString(s, "codec_type");
                if (type == "video")
                {
                    bool attachedPic = false;
                    if (s.TryGetProperty("disposition", out var disp) && disp.ValueKind == JsonValueKind.Object)
                        attachedPic = GetInt(disp, "attached_pic") == 1;
                    if (!attachedPic && video is null) video = s;
                }
                else if (type == "audio")
                {
                    audioStreams++;
                    audio ??= s;
                }
            }

            if (video is null && audio is null)
                throw new MediaProbeException("文件中没有可用的视频流或音频流。");

            // 纯音频文件（仅音频模式下载的音频、或没有视频流的音频文件）：允许通过探测，HasVideo = false，
            // 后续粗剪走音频播放器 / 波形 / 音频流复制导出，不会把它当成视频交给视频播放器。
            bool hasVideo = video is not null;
            double durationSec = GetDouble(root.TryGetProperty("format", out var fmt) ? fmt : default, "duration");
            if (durationSec <= 0 && video is not null) durationSec = GetDouble(video.Value, "duration");
            if (durationSec <= 0 && audio is not null) durationSec = GetDouble(audio.Value, "duration");
            if (durationSec <= 0)
                throw new MediaProbeException("无法确定媒体时长（时长必须大于 0）。");

            double nominal = 0, avg = 0;
            bool vfr = false;
            long size = 0;
            if (root.TryGetProperty("format", out var formatEl))
            {
                var sizeText = GetString(formatEl, "size");
                long.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out size);
            }
            if (size <= 0) size = new FileInfo(filePath).Length;

            var info = new MediaInfo
            {
                FilePath = filePath,
                DurationMs = (long)Math.Round(durationSec * 1000.0),
                VideoCodec = hasVideo ? GetString(video!.Value, "codec_name") : "",
                AudioCodec = audio is null ? null : GetString(audio.Value, "codec_name"),
                Width = hasVideo ? GetInt(video!.Value, "width") : 0,
                Height = hasVideo ? GetInt(video!.Value, "height") : 0,
                AvgFps = 0,
                NominalFps = 0,
                IsVfr = false,
                FormatName = root.TryGetProperty("format", out var f) ? GetString(f, "format_name") : "",
                FileSizeBytes = size,
                PixelFormat = hasVideo ? GetString(video!.Value, "pix_fmt") : null,
                VideoProfile = hasVideo ? GetString(video!.Value, "profile") : null,
                AudioStreams = audioStreams,
                HasVideo = hasVideo
            };

            if (audio is not null)
            {
                var a = audio.Value;
                long.TryParse(GetString(a, "bit_rate"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bitrate);
                info.AudioBitRateBps = bitrate;
                info.AudioSampleRate = GetInt(a, "sample_rate");
                info.AudioChannels = GetInt(a, "channels");
            }

            if (hasVideo)
            {
                var v = video!.Value;
                double avgFpsRate = ParseRate(GetString(v, "avg_frame_rate"));
                double rFps = ParseRate(GetString(v, "r_frame_rate"));
                nominal = rFps > 0 ? rFps : avgFpsRate;
                avg = avgFpsRate > 0 ? avgFpsRate : nominal;
                vfr = avg > 0 && rFps > 0 && Math.Abs(rFps - avg) / Math.Max(avg, rFps) > 0.02;
                info.AvgFps = Math.Round(avg, 3);
                info.NominalFps = Math.Round(nominal, 3);
                info.IsVfr = vfr;
            }
            return info;
        }
        catch (MediaProbeException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MediaProbeException("解析视频信息失败：" + ex.Message, ex);
        }
    }

    public async Task<MediaAnalysis> AnalyzeAsync(string filePath, CancellationToken ct = default)
    {
        var info = await ProbeAsync(filePath, ct);
        var analysis = new MediaAnalysis { Info = info };

        // 纯音频素材没有视频帧 / 关键帧：直接返回空帧表（音频粗剪按时间范围截取，不做关键帧对齐）
        if (!info.HasVideo) return analysis;

        var ffprobe = _tools.FfprobePath;
        if (IsExplicitPath(ffprobe) && !File.Exists(ffprobe)) return analysis;

        try
        {
            var result = await ProcessRunner.RunAsync(ffprobe, new[]
            {
                "-v", "error", "-print_format", "json", "-select_streams", "v:0",
                "-show_entries", "packet=pts_time,dts_time,flags", filePath
            }, TimeSpan.FromSeconds(60), ct);

            if (result.TimedOut || result.ExitCode != 0 || string.IsNullOrWhiteSpace(result.StdOut))
            {
                _logger.Warning("帧/关键帧时间戳扫描失败 {File}: {Error}", filePath, result.TimedOut ? "timeout" : LastErrorLine(result.StdErr));
                return analysis;
            }

            var rawPackets = new List<(long Ms, bool Key)>();
            using var doc = JsonDocument.Parse(result.StdOut);
            if (doc.RootElement.TryGetProperty("packets", out var packets) && packets.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in packets.EnumerateArray())
                {
                    double? t = TryGetSeconds(p, "pts_time");
                    if (t is null) t = TryGetSeconds(p, "dts_time");
                    if (t is null) continue;
                    long ms = (long)Math.Round(t.Value * 1000.0);
                    if (ms < 0) ms = 0;
                    var flags = GetString(p, "flags");
                    rawPackets.Add((ms, flags.Contains('K')));
                }
            }

            if (rawPackets.Count > 0)
            {
                // 解码顺序中，紧跟在关键帧之后、PTS 却早于关键帧的帧 = 开放 GOP / 分层 B 帧的前导帧。
                // -ss 关键帧后这些帧会变成负时间戳；按帧数截取时必须把它们计入总量。
                var leadingFrames = new Dictionary<long, int>();
                for (int idx = 0; idx < rawPackets.Count; idx++)
                {
                    if (!rawPackets[idx].Key) continue;
                    long keyTs = rawPackets[idx].Ms;
                    int lead = 0;
                    for (int j = idx + 1; j < rawPackets.Count; j++)
                    {
                        if (rawPackets[j].Key || rawPackets[j].Ms >= keyTs) break;
                        lead++;
                    }
                    if (!leadingFrames.TryGetValue(keyTs, out var old) || lead > old)
                        leadingFrames[keyTs] = lead;
                }

                var entries = new List<(long Ms, bool Key)>(rawPackets);
                entries.Sort((a, b) => a.Ms != b.Ms ? a.Ms.CompareTo(b.Ms) : (a.Key ? -1 : 1));
                var frames = new List<long>(entries.Count);
                var keys = new List<long>();
                long? last = null;
                foreach (var (ms, key) in entries)
                {
                    if (last.HasValue && ms == last.Value)
                    {
                        if (key && !keys.Contains(ms)) keys.Add(ms);
                        continue;
                    }
                    frames.Add(ms);
                    if (key) keys.Add(ms);
                    last = ms;
                }
                frames.Sort();
                keys.Sort();
                if (keys.Count == 0 || keys[0] != 0) keys.Insert(0, 0);
                if (!leadingFrames.ContainsKey(0)) leadingFrames[0] = 0;

                // VFR：相邻帧间隔明显不均匀（阈值 3ms，排除 30fps 的 33/34ms 舍入抖动）
                if (frames.Count >= 5)
                {
                    long minDelta = long.MaxValue, maxDelta = 0;
                    for (int i = 1; i < frames.Count; i++)
                    {
                        long d = frames[i] - frames[i - 1];
                        if (d <= 0) continue;
                        if (d < minDelta) minDelta = d;
                        if (d > maxDelta) maxDelta = d;
                    }
                    bool measuredVfr = maxDelta - minDelta >= 3;
                    long span = frames[^1] - frames[0];
                    if (measuredVfr && span > 0)
                    {
                        info.IsVfr = true;
                        info.AvgFps = Math.Round((frames.Count - 1) * 1000.0 / span, 3);
                    }
                }

                analysis.FrameTimestampsMs = frames;
                analysis.KeyframesMs = keys;
                analysis.KeyframeLeadingFrames = leadingFrames;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "帧时间戳分析异常 {File}", filePath);
        }

        return analysis;
    }

    private static bool IsExplicitPath(string path) =>
        Path.IsPathRooted(path) || path.Contains(Path.DirectorySeparatorChar) || path.Contains(Path.AltDirectorySeparatorChar);

    private static string GetString(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        };
    }

    private static int GetInt(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i)) return i;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static double GetDouble(JsonElement el, string name)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(name, out var v)) return 0;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return s;
        return 0;
    }

    private static double? TryGetSeconds(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var v)) return null;
        double d = 0;
        if (v.ValueKind == JsonValueKind.String) double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d);
        else if (v.ValueKind == JsonValueKind.Number && !v.TryGetDouble(out d)) return null;
        else if (v.ValueKind != JsonValueKind.Number) return null;
        return double.IsFinite(d) ? d : null;
    }

    private static double ParseRate(string rate)
    {
        if (string.IsNullOrWhiteSpace(rate)) return 0;
        var parts = rate.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
                             && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d != 0)
            return n / d;
        return double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }

    private static string LastErrorLine(string stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "未知错误";
        var lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        return lines.Length == 0 ? "未知错误" : lines[^1].Trim();
    }
}
