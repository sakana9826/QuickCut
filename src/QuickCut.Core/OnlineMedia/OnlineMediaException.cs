using System.Text.RegularExpressions;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Core.OnlineMedia;

/// <summary>在线解析 / 下载过程中的可预期错误：Message 是给普通用户看的中文原因，Detail 是 yt-dlp 原始输出（仅进日志）。</summary>
public sealed class OnlineMediaException : Exception
{
    public OnlineErrorKind Kind { get; }
    public string Detail { get; }

    public OnlineMediaException(OnlineErrorKind kind, string message, string? detail = null, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Detail = detail ?? "";
    }
}

/// <summary>把 yt-dlp / FFmpeg 的英文报错归类为普通用户能看懂的中文原因，同时保留原始日志供开发者排查。</summary>
public static partial class OnlineErrorMapper
{
    public const string ParseFallback = "视频解析失败，可能是链接无效、平台访问受限或需要登录。";
    public const string DownloadFallback = "视频下载失败，请稍后重试；若多次失败，可查看日志了解详情。";

    private const string BotCheckMessage = "平台要求登录验证（人机验证未通过）。请在「设置 → 在线视频」中配置浏览器 Cookie 或导入 Cookie 文件后重试。";
    private const string CookieMessage = "平台需要有效的 Cookie 才能访问。请在「设置 → 在线视频」中配置浏览器 Cookie 或导入 Cookie 文件后重试。";
    private const string LoginMessage = "该视频需要登录后才能访问。请在「设置 → 在线视频」中配置浏览器 Cookie 或导入 Cookie 文件后重试。";
    private const string PrivateMessage = "该视频是私密视频（或仅好友可见），无法访问。";
    private const string GeoMessage = "该视频有地区限制，当前网络所在地区无法访问。";
    private const string DeletedMessage = "视频不存在或已被删除。";
    private const string NoFormatsMessage = "没有找到可用的视频格式（可能需要登录 / Cookie，或该内容不支持下载）。";
    private const string MergeMessage = "音视频合并失败：FFmpeg 不可用或合并出错。请检查「设置」中的 FFmpeg 路径后重试。";
    private const string DiskFullMessage = "磁盘空间不足，无法写入下载文件。请清理磁盘或缓存后重试。";
    private const string RateLimitMessage = "平台请求过于频繁，请稍后再试。";
    private const string ForbiddenMessage = "平台拒绝了访问请求（403）。可能需要登录 / Cookie，或稍后重试。";
    private const string ServerMessage = "平台服务器暂时不可用，请稍后重试。";
    private const string NetworkMessage = "网络连接失败或超时，请检查网络（必要时配置代理）后重试。";
    private const string InvalidUrlMessage = "无法识别这个视频链接，请检查链接是否完整，或粘贴分享文案中的 http(s) 链接。";

    /// <summary>从 yt-dlp 输出中提取最后一条 ERROR 行（没有则取末尾非空行）。</summary>
    public static string ExtractSummary(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .ToList();
        var errorLine = lines.LastOrDefault(l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase));
        var summary = errorLine ?? lines.LastOrDefault() ?? "";
        if (summary.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            summary = summary["ERROR:".Length..].Trim();
        return summary.Length > 500 ? summary[..500] : summary;
    }

    public static (string Message, OnlineErrorKind Kind) Map(string? raw, bool downloadPhase, OnlinePlatform platform = OnlinePlatform.Unknown)
    {
        var summary = ExtractSummary(raw);
        var probe = summary.Length > 0 ? summary : raw ?? "";
        var fallback = downloadPhase ? DownloadFallback : ParseFallback;

        (string, OnlineErrorKind)? hit = Classify(probe);
        if (hit is null)
        {
            // 再对完整输出做一次匹配（部分错误只在 warning 里给出原因）
            hit = Classify(raw ?? "");
        }

        if (hit is not null) return hit.Value;
        return (fallback, OnlineErrorKind.Unknown);
    }

    private static (string, OnlineErrorKind)? Classify(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        if (Regex.IsMatch(text, @"not a bot|bot check|confirm you.{0,4}re not a bot|confirm you are not a bot", RegexOptions.IgnoreCase))
            return (BotCheckMessage, OnlineErrorKind.LoginRequired);

        if (Regex.IsMatch(text, @"fresh cookies|cookies? (?:are|is) (?:no longer valid|invalid|expired|missing)|(?:invalid|expired) cookies?|failed to decrypt|failed to extract cookies|could not (?:copy|find|decrypt).{0,30}cookie|use --cookies|cookies? file.{0,20}(?:not found|does not exist)|cookie database", RegexOptions.IgnoreCase))
            return (CookieMessage, OnlineErrorKind.CookiesRequired);

        if (Regex.IsMatch(text, @"sign in to confirm your age|age[- ]restricted|(?:sign|log) ?in (?:to|required)|login required|you must be logged in|requires? (?:login|authentication)|only available (?:for|to) (?:registered )?users|need to log in|account (?:is )?required|please (?:sign|log) in|this video is only available", RegexOptions.IgnoreCase))
            return (LoginMessage, OnlineErrorKind.LoginRequired);

        if (Regex.IsMatch(text, @"private video|is private|friends only|仅好友|私密", RegexOptions.IgnoreCase))
            return (PrivateMessage, OnlineErrorKind.PrivateVideo);

        if (Regex.IsMatch(text, @"not available in your country|geo.?restrict|blocked it in your country|not available in your region|unavailable in your (?:country|region)|your country|地区限制", RegexOptions.IgnoreCase))
            return (GeoMessage, OnlineErrorKind.GeoRestricted);

        if (Regex.IsMatch(text, @"no space left|not enough space|disk full|enospc", RegexOptions.IgnoreCase))
            return (DiskFullMessage, OnlineErrorKind.DiskFull);

        if (Regex.IsMatch(text, @"ffmpeg|ffprobe", RegexOptions.IgnoreCase) &&
            Regex.IsMatch(text, @"not found|not installed|not available|merging|merge|postprocess|remux|mux|exited|failed|error|unable|location", RegexOptions.IgnoreCase))
            return (MergeMessage, OnlineErrorKind.MergeFailed);

        if (Regex.IsMatch(text, @"video unavailable|has been removed|is no longer available|been deleted|does not exist|video has been|this video is unavailable|this post (?:is|may have been) (?:unavailable|deleted)|unable to find|not found|404|内容不存在|已删除|已下架", RegexOptions.IgnoreCase))
            return (DeletedMessage, OnlineErrorKind.Deleted);

        if (Regex.IsMatch(text, @"no video formats? found|no formats? (?:found|available)|requested format is not available|unsupported format|no video ?formats", RegexOptions.IgnoreCase))
            return (NoFormatsMessage, OnlineErrorKind.NoFormats);

        if (Regex.IsMatch(text, @"http error 429|too many requests|rate.?limit", RegexOptions.IgnoreCase))
            return (RateLimitMessage, OnlineErrorKind.RateLimited);

        if (Regex.IsMatch(text, @"http error 403|403:?\s*forbidden|\bforbidden\b", RegexOptions.IgnoreCase))
            return (ForbiddenMessage, OnlineErrorKind.AccessDenied);

        if (Regex.IsMatch(text, @"http error 5\d\d|internal server error|service unavailable|bad gateway", RegexOptions.IgnoreCase))
            return (ServerMessage, OnlineErrorKind.Network);

        if (Regex.IsMatch(text, @"unable to download|getaddrinfo|name resolution|connection (?:refused|reset|aborted|timed out)|timed out|timeout|network is unreachable|no route to host|ssl|eof occurred|certificate|proxy|urlopen error|remote end closed|incompleteread|temporary failure|transport error", RegexOptions.IgnoreCase))
            return (NetworkMessage, OnlineErrorKind.Network);

        if (Regex.IsMatch(text, @"unsupported url|not a valid url|no suitable extractor|is not a valid|invalid url|unable to extract", RegexOptions.IgnoreCase))
            return (InvalidUrlMessage, OnlineErrorKind.InvalidUrl);

        return null;
    }
}
