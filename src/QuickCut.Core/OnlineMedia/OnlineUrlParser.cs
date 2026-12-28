using System.Text.RegularExpressions;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Core.OnlineMedia;

/// <summary>链接识别：从分享文案中提取 URL、识别平台、校验是否支持。纯本地规则，不访问网络。</summary>
public static partial class OnlineUrlParser
{
    [GeneratedRegex(@"https?://[^\s""'<>，。！？；、]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"^BV[0-9A-Za-z]{10}$")]
    private static partial Regex BvidRegex();

    /// <summary>
    /// 从用户粘贴的内容（可能是一整段分享文案）里提取第一个 http(s) 链接；也接受纯 BV 号。
    /// </summary>
    public static bool TryExtractUrl(string? rawInput, out string url, out string error)
    {
        url = "";
        error = "";
        var raw = (rawInput ?? "").Trim();
        if (raw.Length == 0)
        {
            error = "请先粘贴视频链接。";
            return false;
        }

        if (BvidRegex().IsMatch(raw))
        {
            url = "https://www.bilibili.com/video/" + raw;
            return true;
        }

        var match = UrlRegex().Match(raw);
        if (!match.Success)
        {
            // 容忍没有协议的域名（如 www.bilibili.com/video/BV... 或 youtu.be/xxx）
            var candidate = raw.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (candidate.Contains('.') && !candidate.Contains(' ') && Uri.TryCreate("https://" + candidate, UriKind.Absolute, out var bare) && bare.Host.Contains('.'))
            {
                url = bare.ToString();
                return true;
            }
            error = "链接格式不正确，请粘贴完整的视频链接（例如 https://www.youtube.com/watch?v=...）。";
            return false;
        }

        var text = match.Value.TrimEnd('.', ',', ')', ']', '}', ';', '"', '\'', '。', '，', '）', '】', '、');
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https") || !uri.Host.Contains('.'))
        {
            error = "链接格式不正确，请粘贴完整的视频链接（例如 https://www.youtube.com/watch?v=...）。";
            return false;
        }
        url = text;
        return true;
    }

    /// <summary>仅根据域名识别平台；未知平台返回 Unknown（解析器不会硬编码平台接口，仅用于界面提示与错误归类）。</summary>
    public static OnlinePlatform DetectPlatform(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return OnlinePlatform.Unknown;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            // 允许传入没有协议的部分文本
            if (!Uri.TryCreate("https://" + url.Trim(), UriKind.Absolute, out uri)) return OnlinePlatform.Unknown;
        }

        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        if (host.StartsWith("m.")) host = host[2..];

        if (host == "youtu.be" || host == "youtube.com" || host.EndsWith(".youtube.com") || host == "youtube-nocookie.com")
            return OnlinePlatform.YouTube;
        if (host == "bilibili.com" || host.EndsWith(".bilibili.com") || host == "b23.tv" || host == "bilibili.tv")
            return OnlinePlatform.Bilibili;
        if (host == "xiaohongshu.com" || host.EndsWith(".xiaohongshu.com") || host == "xhslink.com")
            return OnlinePlatform.Xiaohongshu;
        if (host == "douyin.com" || host.EndsWith(".douyin.com") || host == "iesdouyin.com")
            return OnlinePlatform.Douyin;
        if (host == "tiktok.com" || host.EndsWith(".tiktok.com"))
            return OnlinePlatform.TikTok;
        return OnlinePlatform.Unknown;
    }

    /// <summary>校验链接是否可解析，失败时给出面向用户的错误。</summary>
    public static void ValidateSupported(string url, out OnlinePlatform platform, out string error)
    {
        platform = DetectPlatform(url);
        error = platform == OnlinePlatform.Unknown
            ? $"暂不支持该平台。目前支持 {OnlinePlatforms.SupportedListText} 的视频链接。"
            : "";
    }
}
