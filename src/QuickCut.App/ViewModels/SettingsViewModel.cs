using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public sealed class SpeedOption
{
    public double Value { get; init; }
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

public sealed class ThemeOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

public sealed class CookieBrowserOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

public sealed class AudioFormatOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

/// <summary>设置窗口：递归、默认标签预设、默认速度、自动保存、主题、FFmpeg 路径与检测、在线视频与 Cookie。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _original;
    private readonly IFfmpegTools _tools;
    private readonly IYtDlpTools _ytdlp;
    private readonly IDialogService _dialogs;
    private readonly Action? _openOnlineCache;
    private string _statusMessage = "";
    private bool _statusIsError;
    private bool _isDetecting;
    private string _cookieMessage = "";
    private bool _cookieOk;
    private bool _isFetchingCookie;

    public ObservableCollection<PresetOption> PresetOptions { get; } = new();
    public ObservableCollection<SpeedOption> SpeedOptions { get; } = new();
    public ObservableCollection<ThemeOption> ThemeOptions { get; } = new();
    public ObservableCollection<CookieBrowserOption> CookieBrowserOptions { get; } = new();
    public ObservableCollection<AudioFormatOption> AudioFormatOptions { get; } = new();

    public bool Recursive { get; set; }
    public bool AutoSave { get; set; }
    public bool SkipConfirmDialogs { get; set; }
    public int SelectedPresetIndex { get; set; }
    public int SelectedSpeedIndex { get; set; }
    public int SelectedThemeIndex { get; set; }
    public int SelectedAudioFormatIndex { get; set; }
    public string FfmpegPath { get; set; } = "";
    public string FfprobePath { get; set; } = "";

    // ---- 在线视频设置 ----
    private string _onlineOutputDirectory = "";
    private int _selectedCookieBrowserIndex;
    private string _cookieFile = "";
    private string _ytDlpPath = "";
    private string _cacheMaxSizeText = "";
    private string _proxyUrl = "";
    private string _cookieHint = "";

    public string OnlineOutputDirectory { get => _onlineOutputDirectory; set => SetProperty(ref _onlineOutputDirectory, value); }
    public int SelectedCookieBrowserIndex { get => _selectedCookieBrowserIndex; set => SetProperty(ref _selectedCookieBrowserIndex, value); }
    public string CookieFile { get => _cookieFile; set => SetProperty(ref _cookieFile, value); }
    public string YtDlpPath { get => _ytDlpPath; set => SetProperty(ref _ytDlpPath, value); }
    public string CacheMaxSizeText { get => _cacheMaxSizeText; set => SetProperty(ref _cacheMaxSizeText, value); }
    public string ProxyUrl { get => _proxyUrl; set => SetProperty(ref _proxyUrl, value); }
    public string CookieHint { get => _cookieHint; private set => SetProperty(ref _cookieHint, value); }
    public string CookieMessage
    {
        get => _cookieMessage;
        private set { if (SetProperty(ref _cookieMessage, value)) OnPropertyChanged(nameof(HasCookieMessage)); }
    }
    public bool HasCookieMessage => !string.IsNullOrEmpty(_cookieMessage);
    public bool CookieOk
    {
        get => _cookieOk;
        private set => SetProperty(ref _cookieOk, value);
    }
    public bool IsFetchingCookie
    {
        get => _isFetchingCookie;
        private set => SetProperty(ref _isFetchingCookie, value);
    }

    public string DetectMessage { get; private set; } = "";
    public bool DetectOk { get; private set; }
    public bool IsDetecting
    {
        get => _isDetecting;
        private set => SetProperty(ref _isDetecting, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatusMessage)); }
    }
    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public string DataDirectoryHint { get; }

    public RelayCommand BrowseFfmpegCommand { get; }
    public RelayCommand BrowseFfprobeCommand { get; }
    public RelayCommand BrowseOnlineOutputCommand { get; }
    public RelayCommand BrowseCookieFileCommand { get; }
    public RelayCommand BrowseYtDlpCommand { get; }
    public RelayCommand ClearCookieCommand { get; }
    public RelayCommand OpenCookieLoginWindowCommand { get; }
    public AsyncRelayCommand FetchCookieCommand { get; }
    public AsyncRelayCommand DetectCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenOnlineCacheCommand { get; }

    public event Action<bool>? CloseRequested;

    public SettingsViewModel(AppSettings current, IFfmpegTools tools, IYtDlpTools ytdlp, IDialogService dialogs, IReadOnlyList<TagPreset> presets, string dataDirectory, Action? openOnlineCache = null)
    {
        _original = current.Clone();
        _tools = tools;
        _ytdlp = ytdlp;
        _dialogs = dialogs;
        _openOnlineCache = openOnlineCache;
        OpenOnlineCacheCommand = new RelayCommand(() => _openOnlineCache?.Invoke());
        DataDirectoryHint = "数据目录：" + dataDirectory;

        Recursive = current.RecursiveScan;
        AutoSave = current.AutoSave;
        SkipConfirmDialogs = current.SkipConfirmDialogs;
        // 设置里未保存路径时，直接显示当前实际检测到的 FFmpeg / FFprobe 路径
        FfmpegPath = PrefillPath(current.FfmpegPath, tools.FfmpegPath);
        FfprobePath = PrefillPath(current.FfprobePath, tools.FfprobePath);
        OnlineOutputDirectory = current.OnlineOutputDirectory;
        CookieFile = current.CookieFile;
        YtDlpPath = current.YtDlpPath;
        CacheMaxSizeText = current.CacheMaxSizeMb.ToString();
        ProxyUrl = current.ProxyUrl;
        CookieHint = "Cookie 仅保存在本机并传给 yt-dlp，不上传、不写日志。";

        PresetOptions.Add(new PresetOption { PresetId = null, Name = "（不设默认预设）" });
        foreach (var p in presets.OrderBy(p => p.SortOrder))
            PresetOptions.Add(new PresetOption { PresetId = p.Id, Name = p.Name, TagIds = p.TagIds.ToList() });
        SelectedPresetIndex = Math.Max(0, PresetOptions.ToList().FindIndex(o => o.PresetId == current.DefaultTagPresetId));

        foreach (var speed in PlaybackSpeeds.All)
            SpeedOptions.Add(new SpeedOption { Value = speed, Label = (speed == 1.0 ? "1.0×（原速）" : speed.ToString("0.##") + "×") });
        int si = PlaybackSpeeds.All.ToList().FindIndex(s => Math.Abs(s - current.DefaultPlaybackSpeed) < 0.001);
        SelectedSpeedIndex = si < 0 ? 2 : si;

        foreach (var (id, title) in ThemeNames.All)
            ThemeOptions.Add(new ThemeOption { Id = id, Label = title });
        SelectedThemeIndex = Math.Max(0, ThemeOptions.ToList().FindIndex(t => t.Id == ThemeNames.Normalize(current.Theme)));

        foreach (var (id, title) in CookieBrowsers.All)
            CookieBrowserOptions.Add(new CookieBrowserOption { Id = id, Label = title });
        SelectedCookieBrowserIndex = Math.Max(0, CookieBrowserOptions.ToList().FindIndex(o => o.Id == CookieBrowsers.Normalize(current.CookieBrowser)));

        foreach (var (id, title) in AudioFormats.All)
            AudioFormatOptions.Add(new AudioFormatOption { Id = id, Label = title });
        SelectedAudioFormatIndex = Math.Max(0, AudioFormatOptions.ToList().FindIndex(o => o.Id == AudioFormats.Normalize(current.AudioFormat)));

        BrowseFfmpegCommand = new RelayCommand(() => BrowseExe(true));
        BrowseFfprobeCommand = new RelayCommand(() => BrowseExe(false));
        BrowseOnlineOutputCommand = new RelayCommand(BrowseOnlineOutput);
        BrowseCookieFileCommand = new RelayCommand(BrowseCookieFile);
        BrowseYtDlpCommand = new RelayCommand(BrowseYtDlp);
        ClearCookieCommand = new RelayCommand(ClearCookie);
        OpenCookieLoginWindowCommand = new RelayCommand(OpenCookieLoginWindow);
        FetchCookieCommand = new AsyncRelayCommand(FetchCookieAsync, () => !IsFetchingCookie);
        DetectCommand = new AsyncRelayCommand(DetectAsync);
        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));

        // 打开时先显示当前生效的工具状态
        DetectMessage = $"当前使用：FFmpeg = {tools.FfmpegPath} · FFprobe = {tools.FfprobePath}";
        DetectOk = true;
    }

    private void BrowseExe(bool ffmpeg)
    {
        var initial = ffmpeg ? FfmpegPath : FfprobePath;
        string? dir = null;
        if (!string.IsNullOrWhiteSpace(initial))
        {
            try { dir = Path.GetDirectoryName(initial); } catch { dir = null; }
        }
        var picked = _dialogs.PickFile(ffmpeg ? "选择 ffmpeg.exe" : "选择 ffprobe.exe", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*", string.IsNullOrWhiteSpace(dir) ? null : dir);
        if (picked is null) return;
        if (ffmpeg) { FfmpegPath = picked; OnPropertyChanged(nameof(FfmpegPath)); }
        else { FfprobePath = picked; OnPropertyChanged(nameof(FfprobePath)); }
    }

    private void BrowseOnlineOutput()
    {
        var picked = _dialogs.PickFolder("选择在线视频导出文件夹", OnlineOutputDirectory);
        if (picked is not null) { OnlineOutputDirectory = picked; OnPropertyChanged(nameof(OnlineOutputDirectory)); }
    }

    private void BrowseCookieFile()
    {
        var picked = _dialogs.PickFile("选择 Netscape 格式的 Cookie 文件 (cookies.txt)", "Cookie 文件 (*.txt)|*.txt|所有文件 (*.*)|*.*", null);
        if (picked is null) return;
        CookieFile = picked;
        OnPropertyChanged(nameof(CookieFile));
    }

    private void BrowseYtDlp()
    {
        var picked = _dialogs.PickFile("选择 yt-dlp.exe", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*", null);
        if (picked is null) return;
        YtDlpPath = picked;
        OnPropertyChanged(nameof(YtDlpPath));
    }

    private static string PrefillPath(string saved, string resolved)
    {
        if (!string.IsNullOrWhiteSpace(saved)) return saved;
        if (string.IsNullOrWhiteSpace(resolved)) return "";
        try { return File.Exists(resolved) ? resolved : ""; }
        catch { return ""; }
    }

    private void ClearCookie()
    {
        CookieFile = "";
        SelectedCookieBrowserIndex = 0;
        OnPropertyChanged(nameof(CookieFile));
        OnPropertyChanged(nameof(SelectedCookieBrowserIndex));
        SetCookieMessage("", true);
        StatusIsError = false;
        StatusMessage = "已清除 Cookie 配置（保存后生效）。";
    }

    /// <summary>
    /// 启动使用独立 user-data-dir 的 Chrome 登录窗口。
    /// 非默认 profile 不启用 Chrome 127+ 的 App-Bound Encryption，Cookie 为 v10 DPAPI，yt-dlp 可直接读取；
    /// 与用户日常 Chrome 完全隔离，不影响已有登录态。
    /// </summary>
    private void OpenCookieLoginWindow()
    {
        string? chrome = null;
        string[] candidates =
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Google\Chrome\Application\chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) { chrome = c; break; }
        if (chrome is null)
        {
            SetCookieMessage("未找到 Google Chrome，无法打开登录窗口；请手动导出 cookies.txt 后在「Cookie 文件」中选择。", false);
            return;
        }

        try
        {
            var profile = CookieBrowsers.QuickCutChromeProfileDirectory;
            Directory.CreateDirectory(profile);
            var args = $"--user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check https://www.youtube.com https://www.bilibili.com";
            Process.Start(new ProcessStartInfo(chrome, args) { UseShellExecute = true });
            SelectBrowser(CookieBrowsers.QuickCutChrome);
            SetCookieMessage("已打开 QuickCut 专用 Chrome 登录窗口。请登录 YouTube / B站后关闭该窗口，再点「从浏览器获取 Cookie」。", true);
        }
        catch (Exception ex)
        {
            SetCookieMessage("打开登录窗口失败：" + ex.Message, false);
        }
    }

    private static bool IsQuickCutChromeProfileLocked()
    {
        var db = Path.Combine(CookieBrowsers.QuickCutChromeProfileDirectory, "Default", "Network", "Cookies");
        if (!File.Exists(db)) return false;
        try
        {
            using var fs = new FileStream(db, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException) { return true; }
        catch (UnauthorizedAccessException) { return true; }
    }

    private void SetCookieMessage(string message, bool ok)
    {
        CookieOk = ok;
        CookieMessage = message;
    }

    private string SelectedBrowserId => SelectedCookieBrowserIndex >= 0 && SelectedCookieBrowserIndex < CookieBrowserOptions.Count
        ? CookieBrowserOptions[SelectedCookieBrowserIndex].Id
        : "";

    /// <summary>
    /// 从浏览器读取 Cookie：
    /// 已明确选择浏览器时只读取该浏览器，失败直接提示原因，绝不改用其它浏览器；
    /// 未选择浏览器时自动探测本机已安装的浏览器，仅在确实读到 Cookie 时自动选中它。
    /// </summary>
    private async Task FetchCookieAsync()
    {
        if (IsFetchingCookie) return;
        IsFetchingCookie = true;
        SetCookieMessage("正在从浏览器读取 Cookie…", true);
        try
        {
            var overridePath = string.IsNullOrWhiteSpace(YtDlpPath) ? null : YtDlpPath;
            var selectedId = SelectedBrowserId;
            if (selectedId.Length > 0)
            {
                var title = TitleOf(selectedId);
                if (selectedId == CookieBrowsers.QuickCutChrome && IsQuickCutChromeProfileLocked())
                {
                    SetCookieMessage("QuickCut 专用 Chrome 登录窗口还开着，请先关闭该窗口再点「从浏览器获取 Cookie」。", false);
                    return;
                }
                var result = await _ytdlp.ReadBrowserCookiesAsync(selectedId, overridePath);
                // 刚关闭专用 Chrome 登录窗口时，Windows 可能还短暂持有 Cookies 文件锁；稍等再试一次
                if (!result.Success && selectedId == CookieBrowsers.QuickCutChrome && result.Message.Contains("独占", StringComparison.Ordinal))
                {
                    await Task.Delay(1200);
                    result = await _ytdlp.ReadBrowserCookiesAsync(selectedId, overridePath);
                }
                if (result.ToolMissing)
                {
                    SetCookieMessage(result.Message + "。", false);
                    return;
                }
                if (result.Success && result.CookieCount > 0)
                {
                    SetCookieMessage($"已从 {title} 获取 {result.CookieCount} 条 Cookie，保存后生效。", true);
                    return;
                }
                if (result.Success)
                {
                    SetCookieMessage($"已连接 {title}，但未读取到 Cookie；请先在 {title} 登录对应网站后重试。", false);
                    return;
                }
                SetCookieMessage($"无法从 {title} 读取 Cookie：{result.Message}", false);
                return;
            }

            var candidates = BuildBrowserCandidates();
            if (candidates.Count == 0)
            {
                SetCookieMessage("未检测到已安装的浏览器（Edge / Chrome / Firefox / Brave），请手动选择 Cookie 文件。", false);
                return;
            }

            var notes = new List<string>();
            string readableEmpty = "";
            foreach (var (id, title) in candidates)
            {
                var result = await _ytdlp.ReadBrowserCookiesAsync(id, overridePath);
                if (result.ToolMissing)
                {
                    SetCookieMessage(result.Message + "。", false);
                    return;
                }
                if (result.Success && result.CookieCount > 0)
                {
                    SelectBrowser(id);
                    SetCookieMessage($"已从 {title} 获取 {result.CookieCount} 条 Cookie，保存后生效。", true);
                    return;
                }
                if (result.Success)
                {
                    if (readableEmpty.Length == 0) readableEmpty = title;
                }
                else if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    notes.Add($"{title}：{result.Message}");
                }
            }

            if (readableEmpty.Length > 0)
            {
                SetCookieMessage($"已连接 {readableEmpty}，但未读取到 Cookie；请先在浏览器登录对应网站后重试。", false);
                return;
            }

            SetCookieMessage("未能读取浏览器 Cookie。可点「打开登录窗口」用 QuickCut 专用 Chrome 登录 YouTube / B站一次后再获取，或手动选择 cookies.txt。" + (notes.Count > 0 ? " 详情：" + string.Join("；", notes) : ""), false);
        }
        catch (Exception ex)
        {
            SetCookieMessage("读取 Cookie 失败：" + ex.Message, false);
        }
        finally
        {
            IsFetchingCookie = false;
        }
    }

    private List<(string Id, string Title)> BuildBrowserCandidates()
    {
        var installed = new List<(string Id, string Title)>();
        foreach (var (id, title) in CookieBrowsers.All)
        {
            if (id.Length == 0 || id == CookieBrowsers.QuickCutChrome) continue;
            if (HasBrowserProfile(id)) installed.Add((id, title));
        }
        return installed;
    }

    private static bool HasBrowserProfile(string id)
    {
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string? dir = id switch
            {
                "edge" => Path.Combine(local, "Microsoft", "Edge", "User Data"),
                "chrome" => Path.Combine(local, "Google", "Chrome", "User Data"),
                "firefox" => Path.Combine(roaming, "Mozilla", "Firefox", "Profiles"),
                "brave" => Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data"),
                _ => null
            };
            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
        }
        catch { return false; }
    }

    private void SelectBrowser(string id)
    {
        var idx = CookieBrowserOptions.ToList().FindIndex(o => o.Id == id);
        if (idx >= 0) SelectedCookieBrowserIndex = idx;
    }

    private static string TitleOf(string id)
    {
        foreach (var (bid, title) in CookieBrowsers.All)
            if (bid == id) return title;
        return id;
    }

    private async Task DetectAsync()
    {
        if (IsDetecting) return;
        IsDetecting = true;
        DetectMessage = "正在检测 FFmpeg / FFprobe…";
        DetectOk = false;
        OnPropertyChanged(nameof(DetectMessage));
        OnPropertyChanged(nameof(DetectOk));
        try
        {
            var result = await _tools.DetectAsync(FfmpegPath, FfprobePath);
            DetectOk = result.Success;
            if (result.Success)
            {
                DetectOk = true;
                DetectMessage = $"检测通过：{result.Summary}\nFFmpeg：{result.FfmpegPath}\nFFprobe：{result.FfprobePath}" + (result.IsBundled ? "\n（使用的是软件内置的 FFmpeg）" : "");
            }
            else
            {
                DetectMessage = "检测失败：" + result.ErrorMessage;
            }
            OnPropertyChanged(nameof(DetectMessage));
            OnPropertyChanged(nameof(DetectOk));
        }
        catch (Exception ex)
        {
            DetectOk = false;
            DetectMessage = "检测失败：" + ex.Message;
            OnPropertyChanged(nameof(DetectMessage));
            OnPropertyChanged(nameof(DetectOk));
        }
        finally
        {
            IsDetecting = false;
        }
    }

    private void Save() => CloseRequested?.Invoke(true);

    public AppSettings BuildResult()
    {
        var s = _original.Clone();
        s.RecursiveScan = Recursive;
        s.AutoSave = AutoSave;
        s.SkipConfirmDialogs = SkipConfirmDialogs;
        s.FfmpegPath = (FfmpegPath ?? "").Trim().Trim('"');
        s.FfprobePath = (FfprobePath ?? "").Trim().Trim('"');
        s.DefaultTagPresetId = SelectedPresetIndex > 0 && SelectedPresetIndex < PresetOptions.Count ? PresetOptions[SelectedPresetIndex].PresetId : null;
        s.DefaultPlaybackSpeed = SelectedSpeedIndex >= 0 && SelectedSpeedIndex < SpeedOptions.Count ? SpeedOptions[SelectedSpeedIndex].Value : 1.0;
        s.Theme = SelectedThemeIndex >= 0 && SelectedThemeIndex < ThemeOptions.Count ? ThemeOptions[SelectedThemeIndex].Id : ThemeNames.Dark;
        s.AudioFormat = SelectedAudioFormatIndex >= 0 && SelectedAudioFormatIndex < AudioFormatOptions.Count ? AudioFormatOptions[SelectedAudioFormatIndex].Id : AudioFormats.Original;

        s.OnlineOutputDirectory = (OnlineOutputDirectory ?? "").Trim();
        s.CookieBrowser = SelectedCookieBrowserIndex >= 0 && SelectedCookieBrowserIndex < CookieBrowserOptions.Count ? CookieBrowserOptions[SelectedCookieBrowserIndex].Id : "";
        s.CookieFile = (CookieFile ?? "").Trim().Trim('"');
        s.YtDlpPath = (YtDlpPath ?? "").Trim().Trim('"');
        s.ProxyUrl = (ProxyUrl ?? "").Trim();
        s.CacheMaxSizeMb = int.TryParse((CacheMaxSizeText ?? "").Trim(), out var mb) && mb >= 0 ? mb : 2048;
        return s;
    }
}
