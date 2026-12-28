using System.Text.Json;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Infrastructure.OnlineMedia.Resolver;

/// <summary>
/// 把 yt-dlp `--dump-single-json` 的输出转换成 <see cref="OnlineMediaInfo"/> 与可选清晰度列表。
/// 不假设任何平台专有字段：只用 yt-dlp 的通用字段（formats / title / uploader / duration …），
/// 因此 yt-dlp 支持的平台变化时无需改业务代码。
/// </summary>
public static class YtDlpJsonParser
{
    public static OnlineMediaInfo Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new OnlineMediaException(OnlineErrorKind.Unknown, OnlineErrorMapper.ParseFallback, "yt-dlp 返回了空内容");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new OnlineMediaException(OnlineErrorKind.Unknown, OnlineErrorMapper.ParseFallback, "无法解析 yt-dlp 输出：" + ex.Message, ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new OnlineMediaException(OnlineErrorKind.Unknown, OnlineErrorMapper.ParseFallback, "yt-dlp 输出不是 JSON 对象");

            var type = Str(root, "_type");
            var rawFormats = root.TryGetProperty("formats", out var f) && f.ValueKind == JsonValueKind.Array ? f : default;
            var hasEntries = root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array;

            if (string.Equals(type, "playlist", StringComparison.OrdinalIgnoreCase) || (hasEntries && (rawFormats.ValueKind != JsonValueKind.Array || rawFormats.GetArrayLength() == 0)))
            {
                // 多视频合集 / 播放列表：如果同时给了单个视频信息则以视频为准，否则明确提示
                if (rawFormats.ValueKind != JsonValueKind.Array || rawFormats.GetArrayLength() == 0)
                    throw new OnlineMediaException(OnlineErrorKind.PlaylistNotSupported, "暂不支持播放列表 / 合集链接，请粘贴单个视频的链接。", "yt-dlp returned a playlist/entries result");
            }

            var id = Str(root, "id");
            var extractor = Str(root, "extractor_key");
            var extractorName = Str(root, "extractor");
            var webpage = Str(root, "webpage_url");
            var title = Str(root, "title").Trim();
            if (title.Length == 0) title = Str(root, "fulltitle").Trim();
            var uploader = FirstNonEmpty(Str(root, "uploader"), Str(root, "creator"), Str(root, "channel"), Str(root, "uploader_id"));
            var description = Str(root, "description");
            var thumb = PickThumbnail(root);
            var durationSec = Dbl(root, "duration");
            var isLive = Bool(root, "is_live") || string.Equals(Str(root, "live_status"), "is_live", StringComparison.OrdinalIgnoreCase);

            var platform = DetectPlatformFromExtractor(extractor, extractorName, webpage);
            if (isLive)
                throw new OnlineMediaException(OnlineErrorKind.LiveNotSupported, "暂不支持直播视频，请等待直播结束后再试。", "yt-dlp reported is_live=true");

            var formats = BuildFormats(rawFormats);

            return new OnlineMediaInfo
            {
                RemoteId = id,
                Platform = platform,
                Extractor = extractor.Length > 0 ? extractor : extractorName,
                WebPageUrl = webpage,
                Title = title.Length > 0 ? title : (id.Length > 0 ? "在线视频 " + id : "在线视频"),
                Uploader = uploader,
                DurationMs = durationSec is > 0 ? (long)Math.Round(durationSec.Value * 1000) : 0,
                ThumbnailUrl = thumb,
                Description = description,
                IsLive = isLive,
                Formats = formats
            };
        }
    }

    internal static OnlinePlatform DetectPlatformFromExtractor(string extractorKey, string extractorName, string webpageUrl)
    {
        var key = (extractorKey + " " + extractorName).ToLowerInvariant();
        if (key.Contains("youtube") || key.Contains("youtu")) return OnlinePlatform.YouTube;
        if (key.Contains("bilibili")) return OnlinePlatform.Bilibili;
        if (key.Contains("xiaohongshu") || key.Contains("rednote")) return OnlinePlatform.Xiaohongshu;
        if (key.Contains("douyin")) return OnlinePlatform.Douyin;
        if (key.Contains("tiktok")) return OnlinePlatform.TikTok;
        return OnlineUrlParser.DetectPlatform(webpageUrl);
    }

    // ---------------- 清晰度阶梯 ----------------

    private sealed record RawFormat(
        string Id, string Ext, string? VCodec, string? ACodec,
        int? Width, int? Height, double? Fps, double? Tbr, double? Abr, long? Size, bool HasAudio, bool HasVideo);

    private static List<MediaFormat> BuildFormats(JsonElement formatsArray)
    {
        var raws = new List<RawFormat>();
        if (formatsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in formatsArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var id = Str(item, "format_id");
                if (id.Length == 0) continue;
                var ext = Str(item, "ext").ToLowerInvariant();
                var protocol = Str(item, "protocol").ToLowerInvariant();
                var note = Str(item, "format_note").ToLowerInvariant();
                if (protocol.Contains("mhtml") || ext == "mhtml" || note.Contains("storyboard")) continue;
                // 跳过带水印的旧式 download 格式（TikTok 等平台提供）
                if (id.StartsWith("download", StringComparison.OrdinalIgnoreCase)) continue;

                var vcodec = NormalizeCodec(Str(item, "vcodec"));
                var acodec = NormalizeCodec(Str(item, "acodec"));
                if (vcodec is null && acodec is null) continue;

                int? width = (int?)Long(item, "width");
                int? height = (int?)Long(item, "height");
                if (height is null && width is null)
                {
                    var (w, h) = ParseResolution(Str(item, "resolution"));
                    width ??= w; height ??= h;
                }
                long? size = Long(item, "filesize") ?? Long(item, "filesize_approx");
                if (size is <= 0) size = null;

                raws.Add(new RawFormat(
                    id, ext.Length > 0 ? ext : "mp4", vcodec, acodec,
                    width is > 0 ? width : null, height is > 0 ? height : null,
                    Dbl(item, "fps"), Dbl(item, "tbr"), Dbl(item, "abr"), size,
                    HasAudio: acodec is not null, HasVideo: vcodec is not null));
            }
        }

        var audioOnly = raws.Where(r => !r.HasVideo && r.HasAudio).ToList();
        var videoCandidates = raws.Where(r => r.HasVideo).ToList();

        var tiers = new List<MediaFormat>();
        if (videoCandidates.Count > 0)
        {
            var known = videoCandidates.Where(v => v.Height is > 0).ToList();
            var useUnknown = known.Count == 0;
            var pool = useUnknown ? videoCandidates : known;

            // 同分辨率档位选一个最佳视频流：优先兼容性（H.264/MP4）→ 帧率 → 码率 → 体积
            foreach (var group in pool.GroupBy(v => v.Height ?? 0))
            {
                var bestVideo = group
                    .OrderByDescending(VideoPreference)
                    .ThenByDescending(v => v.Fps ?? 0)
                    .ThenByDescending(v => v.Tbr ?? 0)
                    .ThenByDescending(v => v.Size ?? 0)
                    .First();
                tiers.Add(BuildTier(bestVideo, audioOnly, useUnknown));
            }
            tiers = tiers
                .OrderByDescending(t => (long)t.Width * t.Height)
                .ThenByDescending(t => t.Height)
                .ThenByDescending(t => t.Fps ?? 0)
                .ToList();
        }

        if (tiers.Count == 0)
        {
            tiers.Add(new MediaFormat
            {
                Id = "best",
                FormatId = "best",
                Label = "最佳画质（自动）",
                Extension = "mp4",
                IsBest = true
            });
            return tiers;
        }

        // 去重（按选择器）并限制数量
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<MediaFormat>();
        foreach (var t in tiers)
        {
            if (!seen.Add(t.Id)) continue;
            result.Add(t);
            if (result.Count >= 12) break;
        }
        for (int i = 0; i < result.Count; i++) result[i].IsBest = i == 0;

        // 标签：第一档标注「最佳画质」
        for (int i = 0; i < result.Count; i++)
        {
            var t = result[i];
            var label = BuildLabel(t, i == 0);
            t.Label = label;
        }
        return result;
    }

    private static MediaFormat BuildTier(RawFormat v, List<RawFormat> audioOnly, bool unknownHeight)
    {
        string selector, ext;
        string audioCodecLabel;
        long? size = v.Size;

        if (v.HasAudio)
        {
            selector = $"{v.Id}/best";
            ext = v.Ext;
            audioCodecLabel = CodecDisplay(v.ACodec);
        }
        else
        {
            var audio = PickAudio(v.Ext, audioOnly);
            if (audio is not null)
            {
                selector = $"{v.Id}+{audio.Id}/{v.Id}+bestaudio/best";
                ext = MergeExtension(v.Ext, audio.Ext);
                audioCodecLabel = CodecDisplay(audio.ACodec);
                size = v.Size is not null && audio.Size is not null ? v.Size + audio.Size : null;
            }
            else
            {
                selector = $"{v.Id}/best";
                ext = v.Ext;
                audioCodecLabel = "无音轨";
            }
        }

        return new MediaFormat
        {
            Id = selector,
            FormatId = v.Id,
            Extension = ext,
            Width = v.Width ?? 0,
            Height = v.Height ?? 0,
            Fps = v.Fps,
            VideoCodec = CodecDisplay(v.VCodec),
            AudioCodec = audioCodecLabel,
            EstimatedSizeBytes = size
        };
    }

    /// <summary>同一分辨率下挑选最佳视频流的偏好分：H.264/MP4 最兼容，其次 HEVC、AV1、VP9。</summary>
    private static int VideoPreference(RawFormat v)
    {
        int codec = CodecRank(v.VCodec);
        int ext = v.Ext switch { "mp4" => 3, "webm" => 2, "mkv" => 1, "mov" => 1, _ => 0 };
        return codec * 10 + ext;
    }

    private static int CodecRank(string? codec)
    {
        var c = (codec ?? "").ToLowerInvariant();
        if (c.StartsWith("avc") || c.StartsWith("h264")) return 4;
        if (c.StartsWith("hev") || c.StartsWith("hvc") || c.StartsWith("h265")) return 3;
        if (c.StartsWith("av01") || c.StartsWith("av1")) return 2;
        if (c.StartsWith("vp09") || c.StartsWith("vp9")) return 1;
        if (c.StartsWith("vp8")) return 0;
        return 1;
    }

    private static RawFormat? PickAudio(string videoExt, List<RawFormat> audioOnly)
    {
        if (audioOnly.Count == 0) return null;
        // 与视频容器一致的音频优先（mp4 → m4a，webm → webm/opus），其次 AAC/m4a，再按码率
        string preferredExt = videoExt == "webm" ? "webm" : "m4a";
        return audioOnly
            .OrderByDescending(a => a.Ext == preferredExt)
            .ThenByDescending(a => (a.ACodec ?? "").StartsWith("mp4a") || (a.ACodec ?? "").StartsWith("aac"))
            .ThenByDescending(a => a.Abr ?? a.Tbr ?? 0)
            .ThenByDescending(a => a.Size ?? 0)
            .First();
    }

    private static string MergeExtension(string videoExt, string audioExt)
    {
        var ve = videoExt.TrimStart('.').ToLowerInvariant();
        var ae = audioExt.TrimStart('.').ToLowerInvariant();
        if (ve == ae) return ve;
        if (ve == "mp4" && (ae == "m4a" || ae == "mp4" || ae == "aac")) return "mp4";
        if (ve == "m4a" || ve == "aac") return "mp4";
        if (ve == "webm" && ae == "webm") return "webm";
        return "mkv";
    }

    private static string BuildLabel(MediaFormat t, bool best)
    {
        var parts = new List<string>();
        if (!best && t.Height > 0)
        {
            int shortSide = t.Width > 0 ? Math.Min(t.Width, t.Height) : t.Height;
            parts.Add(shortSide >= 4320 ? "4320p (8K)" : shortSide >= 2160 ? "2160p (4K)" : shortSide >= 1440 ? "1440p (2K)" : $"{shortSide}p");
        }
        if (best) parts.Add(t.Height > 0 ? "最佳画质" : "最佳画质（自动）");
        if (t.Fps is > 0) parts.Add($"{t.Fps.Value:0.##}fps");
        if (!string.IsNullOrWhiteSpace(t.VideoCodec)) parts.Add(t.VideoCodec);
        if (!string.IsNullOrWhiteSpace(t.AudioCodec) && t.AudioCodec != "无音轨") parts.Add(t.AudioCodec);
        parts.Add(t.Extension.ToUpperInvariant());
        if (t.EstimatedSizeBytes is > 0) parts.Add("约 " + MediaFormat.FormatBytes(t.EstimatedSizeBytes.Value));
        return string.Join(" · ", parts);
    }

    private static string CodecDisplay(string? codec)
    {
        var c = (codec ?? "").Trim().ToLowerInvariant();
        if (c.Length == 0 || c == "none") return "";
        if (c.StartsWith("avc") || c.StartsWith("h264")) return "H.264";
        if (c.StartsWith("hev") || c.StartsWith("hvc") || c.StartsWith("h265")) return "HEVC";
        if (c.StartsWith("av01") || c.StartsWith("av1")) return "AV1";
        if (c.StartsWith("vp09") || c.StartsWith("vp9")) return "VP9";
        if (c.StartsWith("vp8")) return "VP8";
        if (c.StartsWith("mp4a") || c.StartsWith("aac")) return "AAC";
        if (c.StartsWith("mp3")) return "MP3";
        if (c.StartsWith("opus")) return "Opus";
        if (c.StartsWith("vorbis")) return "Vorbis";
        if (c.StartsWith("flac")) return "FLAC";
        if (c.StartsWith("mpeg4")) return "MPEG-4";
        return c.ToUpperInvariant();
    }

    private static (int? W, int? H) ParseResolution(string resolution)
    {
        var parts = resolution.ToLowerInvariant().Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h)) return (w, h);
        return (null, null);
    }

    // ---------------- JSON helpers ----------------

    private static string Str(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => ""
        };
    }

    private static double? Dbl(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ds)) return ds;
        return null;
    }

    private static long? Long(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt64(out var l)) return l;
            if (v.TryGetDouble(out var d)) return (long)d;
        }
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var ls)) return ls;
        return null;
    }

    private static bool Bool(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.Number => v.TryGetInt64(out var n) && n != 0,
            _ => false
        };
    }

    private static string? NormalizeCodec(string codec)
    {
        var c = codec.Trim();
        if (c.Length == 0 || c.Equals("none", StringComparison.OrdinalIgnoreCase)) return null;
        return c;
    }

    private static string FirstNonEmpty(params string[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";

    private static string? PickThumbnail(JsonElement root)
    {
        var direct = Str(root, "thumbnail");
        if (direct.Length > 0) return direct;
        if (root.TryGetProperty("thumbnails", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            string? best = null;
            long bestW = -1;
            foreach (var t in arr.EnumerateArray())
            {
                if (t.ValueKind != JsonValueKind.Object) continue;
                var u = Str(t, "url");
                if (u.Length == 0) continue;
                var w = Long(t, "width") ?? 0;
                if (w >= bestW) { bestW = w; best = u; }
            }
            return best;
        }
        return null;
    }
}
