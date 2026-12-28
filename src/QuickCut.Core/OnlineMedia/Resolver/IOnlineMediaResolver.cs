using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.Core.OnlineMedia.Resolver;

/// <summary>在线工具（yt-dlp / FFmpeg / Cookie）运行配置。修改设置后由组合根调用 Configure 推送。</summary>
public sealed class OnlineToolOptions
{
    /// <summary>yt-dlp 可执行文件路径；留空 = 自动查找。</summary>
    public string YtDlpPath { get; set; } = "";
    /// <summary>从哪个浏览器读取 Cookie：""（不使用）、edge、chrome、firefox、brave。</summary>
    public string CookieBrowser { get; set; } = "";
    /// <summary>Netscape 格式 Cookie 文件路径；与浏览器 Cookie 可同时使用。</summary>
    public string CookieFile { get; set; } = "";
    /// <summary>FFmpeg 所在目录（传给 yt-dlp --ffmpeg-location，用于音视频合并）。</summary>
    public string FfmpegDirectory { get; set; } = "";
    /// <summary>可选网络代理（如 http://127.0.0.1:7890；留空 = 使用 yt-dlp 默认/系统环境变量代理）。</summary>
    public string ProxyUrl { get; set; } = "";

    public OnlineToolOptions Clone() => new()
    {
        YtDlpPath = YtDlpPath,
        CookieBrowser = CookieBrowser,
        CookieFile = CookieFile,
        FfmpegDirectory = FfmpegDirectory,
        ProxyUrl = ProxyUrl
    };
}

/// <summary>
/// 平台解析统一接口。业务代码只依赖这个接口，具体解析全部由 yt-dlp 子进程完成，
/// 不在业务代码里硬编码任何平台接口。
/// </summary>
public interface IOnlineMediaResolver
{
    /// <summary>推送当前 yt-dlp 路径、Cookie 配置与 FFmpeg 目录。</summary>
    void Configure(OnlineToolOptions options);

    /// <summary>仅根据链接域名识别平台（不访问网络）。</summary>
    OnlinePlatform DetectPlatform(string url);

    /// <summary>解析视频元数据（标题、作者、时长、封面、可用清晰度）。失败抛出 <see cref="OnlineMediaException"/>。</summary>
    Task<OnlineMediaInfo> GetVideoInfoAsync(string url, CancellationToken ct = default);

    /// <summary>获取可用下载清晰度（按画质从高到低，第一项为默认最佳画质）。</summary>
    Task<IReadOnlyList<MediaFormat>> GetAvailableFormatsAsync(string url, CancellationToken ct = default);

    /// <summary>下载并合并音视频到指定目录（不重新编码，优先保持原始编码）。</summary>
    Task<DownloadResult> DownloadAsync(DownloadRequest request, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default);

    /// <summary>取消当前正在进行的下载（结束 yt-dlp 进程树，保留 .part 供下次断点续传）。</summary>
    void CancelDownload();

    /// <summary>获取当前下载状态快照。</summary>
    DownloadStatusSnapshot GetDownloadStatus();
}
