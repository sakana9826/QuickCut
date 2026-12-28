namespace QuickCut.Core.OnlineMedia.Services;

public sealed class YtDlpVersionResult
{
    public bool Success { get; init; }
    public string Path { get; init; } = "";
    public string Version { get; init; } = "";
    public string ErrorMessage { get; init; } = "";
    public bool IsBundled { get; init; }
    public string Summary => Success ? $"yt-dlp {Version}" : ErrorMessage;
}

/// <summary>yt-dlp 可执行文件定位、版本检测与独立更新（不依赖 yt-dlp 自带的自我更新即可升级）。</summary>
public interface IYtDlpTools
{
    string YtDlpPath { get; }
    void Configure(string? overridePath);
    Task<YtDlpVersionResult> DetectAsync(string? overridePath, CancellationToken ct = default);

    /// <summary>从 GitHub 下载最新版 yt-dlp.exe 到用户数据目录（tools/yt-dlp/yt-dlp.exe），成功后优先使用它。</summary>
    Task<YtDlpVersionResult> UpdateAsync(CancellationToken ct = default);
}
