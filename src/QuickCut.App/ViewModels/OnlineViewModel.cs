using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Threading;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure;
using Serilog;

namespace QuickCut.App.ViewModels;

/// <summary>
/// 在线视频页：粘贴链接 → 解析 → 选清晰度 → 下载 → 交给现有粗剪引擎。
/// 仅负责界面状态与队列展示；解析/下载/缓存/校验由独立模块完成。
/// </summary>
public sealed class OnlineViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly IMediaDownloadService _download;
    private readonly IMediaQueueService _queue;
    private readonly IMediaCacheService _cache;
    private readonly IYtDlpTools _ytdlp;
    private readonly ISettingsService _settings;
    private readonly IDialogService _dialogs;
    private readonly AppPaths _paths;
    private readonly Dispatcher _dispatcher;

    private readonly HashSet<string> _thumbnailAttempted = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _thumbnailLock = new(1, 1);

    private string _urlInput = "";
    private string _statusMessage = "";
    private bool _statusIsError;
    private bool _isBusy;
    private bool _isBatchDownloading;
    private bool _isUpdatingYtDlp;
    private bool _isCleaningCache;
    private string _ytDlpText = "正在检测 yt-dlp…";
    private bool _ytDlpOk;
    private string _cookieSummary = "";
    private string _cacheUsageText = "正在统计缓存…";
    private string _cacheUsageDetail = "";
    private string _queueSummary = "队列为空";
    private string _outputDirectory = "";
    private OnlineItemViewModel? _selectedItem;
    private bool _isAudioMode;
    private int _selectedAudioFormatIndex;

    public event Action? QueueChanged;

    public ObservableCollection<OnlineItemViewModel> Items { get; } = new();

    public OnlineViewModel(
        MainViewModel owner,
        IMediaDownloadService download,
        IMediaQueueService queue,
        IMediaCacheService cache,
        IYtDlpTools ytdlp,
        ISettingsService settings,
        IDialogService dialogs,
        AppPaths paths)
    {
        _owner = owner;
        _download = download;
        _queue = queue;
        _cache = cache;
        _ytdlp = ytdlp;
        _settings = settings;
        _dialogs = dialogs;
        _paths = paths;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _download.TaskChanged += OnTaskChanged;

        AddCommand = new AsyncRelayCommand(AddAsync, () => !IsBusy && !IsBatchDownloading, ex => SetStatus("解析失败：" + ex.Message, true));
        PasteCommand = new RelayCommand(PasteFromClipboard);
        DownloadAllCommand = new AsyncRelayCommand(DownloadAllAsync, () => !IsBatchDownloading && !IsBusy, ex => SetStatus("批量下载失败：" + ex.Message, true));
        CancelCurrentCommand = new RelayCommand(CancelCurrentDownload, () => IsDownloadingAny);
        StartCutCommand = new AsyncRelayCommand(StartCutAsync, () => CanStartCut, ex => SetStatus("进入粗剪失败：" + ex.Message, true));
        UpdateYtDlpCommand = new AsyncRelayCommand(UpdateYtDlpAsync, () => !IsUpdatingYtDlp, ex => SetStatus("更新 yt-dlp 失败：" + ex.Message, true));
        CleanupCacheCommand = new AsyncRelayCommand(CleanupCacheAsync, () => !IsCleaningCache && !IsBatchDownloading, ex => SetStatus("清理缓存失败：" + ex.Message, true));
        RefreshCacheCommand = new AsyncRelayCommand(RefreshCacheUsageAsync);
        BrowseOutputCommand = new RelayCommand(BrowseOutput);
        OpenSettingsCommand = new AsyncRelayCommand(() => _owner.OpenSettingsDrawerAsync(), onError: ex => SetStatus("打开设置失败：" + ex.Message, true));
        SelectCommand = new RelayCommand<OnlineItemViewModel>(item => { if (item is not null) SelectedItem = item; });
        BackCommand = new RelayCommand(() => _owner.NavigateHome());
        SetModeCommand = new RelayCommand<string>(mode => IsAudioMode = string.Equals(mode, "audio", StringComparison.OrdinalIgnoreCase));
    }

    // ---------------- 绑定属性 ----------------

    public string UrlInput
    {
        get => _urlInput;
        set => SetProperty(ref _urlInput, value ?? "");
    }

    // ---------------- 视频 / 仅音频模式 ----------------

    public bool IsAudioMode
    {
        get => _isAudioMode;
        set
        {
            if (!SetProperty(ref _isAudioMode, value)) return;
            OnPropertyChanged(nameof(IsVideoMode));
            OnPropertyChanged(nameof(ModeHint));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
    public bool IsVideoMode => !_isAudioMode;
    public string ModeHint => IsAudioMode
        ? "仅音频模式：只下载最佳音频流（bestaudio），不下载视频流；默认保留原始编码，不转码；选择 MP3 / M4A / WAV 时用 FFmpeg 转换。下载后进入音频粗剪（音频播放器 + 波形 + I/O 打点）。"
        : "视频模式：下载视频（含音频），解析后可选清晰度；下载完成后进入同一套视频粗剪流程。";
    public IReadOnlyList<string> AudioFormatLabels { get; } = AudioFormats.All.Select(a => a.Title).ToList();
    public int SelectedAudioFormatIndex
    {
        get => _selectedAudioFormatIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, AudioFormats.All.Count - 1);
            if (!SetProperty(ref _selectedAudioFormatIndex, clamped)) return;
            _owner.Settings.AudioFormat = AudioFormats.All[clamped].Id;
            _ = SaveAudioFormatAsync();
        }
    }
    private async Task SaveAudioFormatAsync()
    {
        try { await _settings.SaveAsync(_owner.Settings); }
        catch (Exception ex) { Log.Debug(ex, "保存默认音频格式失败"); }
    }
    public RelayCommand<string> SetModeCommand { get; }

    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatus)); }
    }
    public bool HasStatus => !string.IsNullOrEmpty(_statusMessage);

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsBusyOverall));
            OnPropertyChanged(nameof(CanStartCut));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsBatchDownloading
    {
        get => _isBatchDownloading;
        private set
        {
            if (!SetProperty(ref _isBatchDownloading, value)) return;
            OnPropertyChanged(nameof(IsBusyOverall));
            OnPropertyChanged(nameof(CanStartCut));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsBusyOverall => IsBusy || IsBatchDownloading;

    public bool IsUpdatingYtDlp
    {
        get => _isUpdatingYtDlp;
        private set { if (SetProperty(ref _isUpdatingYtDlp, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }

    public bool IsCleaningCache
    {
        get => _isCleaningCache;
        private set { if (SetProperty(ref _isCleaningCache, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }

    public string YtDlpText
    {
        get => _ytDlpText;
        private set => SetProperty(ref _ytDlpText, value);
    }
    public bool YtDlpOk
    {
        get => _ytDlpOk;
        private set => SetProperty(ref _ytDlpOk, value);
    }

    public string CookieSummary
    {
        get => _cookieSummary;
        private set => SetProperty(ref _cookieSummary, value);
    }

    public string CacheUsageText
    {
        get => _cacheUsageText;
        private set => SetProperty(ref _cacheUsageText, value);
    }
    public string CacheUsageDetail
    {
        get => _cacheUsageDetail;
        private set { if (SetProperty(ref _cacheUsageDetail, value)) OnPropertyChanged(nameof(HasCacheUsageDetail)); }
    }
    public bool HasCacheUsageDetail => !string.IsNullOrEmpty(_cacheUsageDetail);

    public string QueueSummary
    {
        get => _queueSummary;
        private set => SetProperty(ref _queueSummary, value);
    }

    public string OutputDirectory
    {
        get => _outputDirectory;
        set { if (SetProperty(ref _outputDirectory, value ?? "")) OnPropertyChanged(nameof(OutputDirectoryHint)); }
    }
    public string OutputDirectoryHint => "在线视频导出的片段统一放在这个文件夹（原下载缓存不会被修改）";

    public OnlineItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (!SetProperty(ref _selectedItem, value)) return;
            OnPropertyChanged(nameof(HasSelection));
            if (value is not null) _ = StartThumbnailLoadAsync(value);
        }
    }
    public bool HasSelection => _selectedItem is not null;

    public bool HasItems => Items.Count > 0;

    public bool IsDownloadingAny
    {
        get
        {
            var currentId = _download.CurrentTaskId;
            return currentId is not null || Items.Any(i => i.IsDownloading);
        }
    }

    public bool CanStartCut => Items.Count > 0 && !IsBusy && !IsBatchDownloading;

    public string DefaultOutputDirectory => Path.Combine(_paths.RootDirectory, "Exports");

    public AsyncRelayCommand AddCommand { get; }
    public RelayCommand PasteCommand { get; }
    public AsyncRelayCommand DownloadAllCommand { get; }
    public RelayCommand CancelCurrentCommand { get; }
    public AsyncRelayCommand StartCutCommand { get; }
    public AsyncRelayCommand UpdateYtDlpCommand { get; }
    public AsyncRelayCommand CleanupCacheCommand { get; }
    public AsyncRelayCommand RefreshCacheCommand { get; }
    public RelayCommand BrowseOutputCommand { get; }
    public AsyncRelayCommand OpenSettingsCommand { get; }
    public RelayCommand<OnlineItemViewModel> SelectCommand { get; }
    public RelayCommand BackCommand { get; }

    // ---------------- 激活与刷新 ----------------

    public async Task ActivateAsync()
    {
        try
        {
            var s = _owner.Settings;
            if (!string.IsNullOrWhiteSpace(s.OnlineOutputDirectory)) OutputDirectory = s.OnlineOutputDirectory;
            else if (string.IsNullOrWhiteSpace(OutputDirectory)) OutputDirectory = DefaultOutputDirectory;
            SyncAudioFormatFromSettings(s);
            CookieSummary = BuildCookieSummary(s);

            await ReloadQueueAsync();
            await RefreshYtDlpAsync();
            await RefreshCacheUsageAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "刷新在线视频页失败");
        }
    }

    /// <summary>设置保存后由主窗口调用：同步 Cookie/输出目录/yt-dlp 状态。</summary>
    private void SyncAudioFormatFromSettings(AppSettings s)
    {
        var fmt = AudioFormats.Normalize(s.AudioFormat);
        int idx = 0;
        for (int i = 0; i < AudioFormats.All.Count; i++) if (AudioFormats.All[i].Id == fmt) { idx = i; break; }
        if (_selectedAudioFormatIndex == idx) return;
        _selectedAudioFormatIndex = idx;
        OnPropertyChanged(nameof(SelectedAudioFormatIndex));
    }

    public async Task OnSettingsChangedAsync()
    {
        var s = _owner.Settings;
        OutputDirectory = string.IsNullOrWhiteSpace(s.OnlineOutputDirectory) ? DefaultOutputDirectory : s.OnlineOutputDirectory;
        CookieSummary = BuildCookieSummary(s);
        await RefreshYtDlpAsync();
        await RefreshCacheUsageAsync();
    }

    private async Task ReloadQueueAsync()
    {
        var selectedId = SelectedItem?.Id;
        var tasks = await _queue.GetQueueAsync();
        Items.Clear();
        foreach (var t in tasks)
        {
            var item = new OnlineItemViewModel(this, t);
            Items.Add(item);
        }
        SelectedItem = (selectedId is null ? null : Items.FirstOrDefault(i => i.Id == selectedId))
                       ?? Items.FirstOrDefault();
        foreach (var item in Items) _ = StartThumbnailLoadAsync(item);
        UpdateSummaries();
    }

    public void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message ?? "";
    }

    private void ClearStatus() => SetStatus("", false);

    private string BuildCookieSummary(AppSettings s)
    {
        var parts = new List<string>();
        var browser = CookieBrowsers.Normalize(s.CookieBrowser);
        if (browser.Length > 0)
        {
            var title = CookieBrowsers.All.FirstOrDefault(b => b.Id == browser).Title ?? browser;
            parts.Add("浏览器 " + title);
        }
        if (!string.IsNullOrWhiteSpace(s.CookieFile))
            parts.Add("文件 " + Path.GetFileName(s.CookieFile));
        return parts.Count == 0
            ? "未配置 Cookie（公开视频一般无需登录；需要登录/被要求验证时可在设置中授权）"
            : "已配置：" + string.Join(" + ", parts) + "（仅保存在本机，不会上传）";
    }

    private async Task RefreshYtDlpAsync()
    {
        try
        {
            var res = await _ytdlp.DetectAsync(_owner.Settings.YtDlpPath);
            YtDlpOk = res.Success;
            YtDlpText = res.Success
                ? $"yt-dlp {res.Version}" + (res.IsBundled ? "（随包携带）" : "（已找到）")
                : "未找到 yt-dlp 解析引擎：" + res.ErrorMessage;
        }
        catch (Exception ex)
        {
            YtDlpOk = false;
            YtDlpText = "yt-dlp 检测失败：" + ex.Message;
        }
    }

    private async Task RefreshCacheUsageAsync()
    {
        try
        {
            var u = await _cache.GetUsageAsync();
            CacheUsageText = $"缓存占用 {MediaFormat.FormatBytes(u.TotalBytes)}（下载 {MediaFormat.FormatBytes(u.DownloadsBytes)} · 缩略图 {MediaFormat.FormatBytes(u.ThumbnailsBytes)} · 临时 {MediaFormat.FormatBytes(u.TempBytes)}）";
            CacheUsageDetail = u.UnusedBytes > 0
                ? $"其中可清理 {MediaFormat.FormatBytes(u.UnusedBytes)}（{u.UnusedFileCount} 个文件，未被队列或粗剪项目引用）"
                : "没有被队列或粗剪项目引用的未使用缓存";
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "统计缓存用量失败");
            CacheUsageText = "缓存占用统计失败";
        }
    }

    private void UpdateSummaries()
    {
        int ready = Items.Count(i => i.IsReady);
        int downloading = Items.Count(i => i.IsDownloading);
        int done = Items.Count(i => i.IsCompleted);
        int failed = Items.Count(i => i.IsFailed || i.IsCancelled);
        int pending = ready + failed + downloading;
        QueueSummary = Items.Count == 0
            ? "队列为空：在上方粘贴视频链接开始解析"
            : $"待处理 {pending} 个（含下载中 {downloading}）· 已下载 {done} 个 · 失败/取消 {failed} 个";
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CanStartCut));
        OnPropertyChanged(nameof(IsDownloadingAny));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        QueueChanged?.Invoke();
    }

    // ---------------- 解析入队 ----------------

    private async Task AddAsync()
    {
        var input = (UrlInput ?? "").Trim();
        if (input.Length == 0)
        {
            SetStatus("请先粘贴视频链接（YouTube / Bilibili / 小红书 / 抖音 / TikTok）。", true);
            return;
        }
        IsBusy = true;
        var audioFormat = AudioFormats.All[Math.Clamp(_selectedAudioFormatIndex, 0, AudioFormats.All.Count - 1)].Id;
        SetStatus(IsAudioMode ? "正在解析音频信息（仅音频模式），请稍候…" : "正在解析视频信息，请稍候…", false);
        try
        {
            var result = await _download.AddUrlAsync(input, IsAudioMode ? MediaMode.Audio : MediaMode.Video, audioFormat);
            ApplyTaskUpdate(result.Task);
            SelectedItem = Items.FirstOrDefault(i => i.Id == result.Task.Id) ?? SelectedItem;
            UrlInput = "";
            SetStatus(result.Message, false);
        }
        catch (OnlineMediaException ex)
        {
            Log.Warning("解析链接失败（{Kind}）：{Message}", ex.Kind, ex.Message);
            SetStatus(ex.Message, true);
        }
        catch (OperationCanceledException)
        {
            SetStatus("解析已取消。", false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "解析链接出现未预期异常");
            SetStatus(OnlineErrorMapper.ParseFallback, true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void PasteFromClipboard()
    {
        try
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                SetStatus("剪贴板里没有文字。", true);
                return;
            }
            UrlInput = text.Trim();
            ClearStatus();
        }
        catch (Exception ex)
        {
            SetStatus("读取剪贴板失败：" + ex.Message, true);
        }
    }

    // ---------------- 队列事件 ----------------

    private void OnTaskChanged(DownloadTask task)
    {
        try
        {
            if (_dispatcher.CheckAccess()) ApplyTaskUpdate(task);
            else _dispatcher.BeginInvoke(new Action(() => ApplyTaskUpdate(task)));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "在线任务事件处理失败");
        }
    }

    private void ApplyTaskUpdate(DownloadTask task)
    {
        var item = Items.FirstOrDefault(i => i.Id == task.Id);
        if (!task.InQueue)
        {
            if (item is not null)
            {
                Items.Remove(item);
                if (ReferenceEquals(SelectedItem, item)) SelectedItem = Items.FirstOrDefault();
            }
            UpdateSummaries();
            return;
        }

        if (item is null)
        {
            item = new OnlineItemViewModel(this, task);
            int index = Items.Count;
            for (int i = 0; i < Items.Count; i++)
            {
                if (Items[i].SortOrder > item.SortOrder) { index = i; break; }
            }
            Items.Insert(index, item);
            _ = StartThumbnailLoadAsync(item);
        }
        else
        {
            item.Update(task);
        }

        if (SelectedItem is null) SelectedItem = item;
        UpdateSummaries();
    }

    // ---------------- 缩略图缓存 ----------------

    private async Task StartThumbnailLoadAsync(OnlineItemViewModel item)
    {
        try
        {
            var task = item.TaskSnapshot;
            if (!string.IsNullOrWhiteSpace(task.ThumbnailPath) && File.Exists(task.ThumbnailPath)) return;
            if (string.IsNullOrWhiteSpace(task.ThumbnailUrl)) return;
            if (!_thumbnailAttempted.Add(item.Id)) return;

            await _thumbnailLock.WaitAsync();
            try
            {
                var thumbPath = _cache.GetThumbnailPath(task.Id, ".jpg");
                if (!File.Exists(thumbPath))
                {
                    using var http = CreateHttpClient();
                    using var resp = await http.GetAsync(task.ThumbnailUrl);
                    if (!resp.IsSuccessStatusCode) return;
                    var bytes = await resp.Content.ReadAsByteArrayAsync();
                    if (bytes.Length == 0 || bytes.Length > 8 * 1024 * 1024) return;
                    Directory.CreateDirectory(_cache.ThumbnailsDirectory);
                    await File.WriteAllBytesAsync(thumbPath, bytes);
                }
                await _download.SetThumbnailPathAsync(task.Id, thumbPath);
                _ = _dispatcher.BeginInvoke(new Action(() => item.ReloadThumbnail()));
            }
            finally
            {
                _thumbnailLock.Release();
            }
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "加载封面失败：{Id}", item.Id);
        }
    }

    private HttpClient CreateHttpClient()
    {
        var proxy = (_owner.Settings.ProxyUrl ?? "").Trim();
        if (proxy.Length > 0)
        {
            try
            {
                var handler = new HttpClientHandler { Proxy = new System.Net.WebProxy(proxy), UseProxy = true };
                return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "创建代理客户端失败，回退默认网络");
            }
        }
        return new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    // ---------------- 任务操作 ----------------

    internal async Task ChangeAudioFormatAsync(OnlineItemViewModel item, string audioFormat)
    {
        try
        {
            var updated = await _download.SetAudioFormatAsync(item.Id, audioFormat);
            if (updated is not null) ApplyTaskUpdate(updated);
        }
        catch (Exception ex)
        {
            SetStatus("修改音频格式失败：" + ex.Message, true);
            item.Update(item.TaskSnapshot);
        }
    }

    internal async Task ChangeFormatAsync(OnlineItemViewModel item, MediaFormat format)
    {
        try
        {
            var updated = await _download.SetFormatAsync(item.Id, format);
            if (updated is not null) ApplyTaskUpdate(updated);
        }
        catch (Exception ex)
        {
            SetStatus("修改清晰度失败：" + ex.Message, true);
            item.Update(item.TaskSnapshot);
        }
    }

    internal async Task DownloadItemAsync(OnlineItemViewModel item)
    {
        if (_download.IsDownloading)
        {
            SetStatus("已有下载正在进行。当前版本同一时间只下载一个视频，请等待完成或先取消当前下载。", true);
            return;
        }
        SetStatus($"正在下载：{item.Title}…", false);
        try
        {
            var task = await _download.DownloadTaskAsync(item.Id);
            if (task is null) { SetStatus("下载任务已不存在。", true); return; }
            ApplyTaskUpdate(task);
            if (task.Status == DownloadStatus.Completed)
                SetStatus($"下载完成：{task.Title}（{MediaFormat.FormatBytes(task.FileSizeBytes)}）。可点击「开始在线粗剪」进入粗剪。", false);
            else if (task.Status == DownloadStatus.Failed)
                SetStatus(task.ErrorMessage ?? "下载失败，请重试。", true);
            else if (task.Status == DownloadStatus.Cancelled)
                SetStatus("下载已取消，可点击「重试」继续下载（支持断点续传）。", false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "下载任务异常：{Task}", item.Id);
            SetStatus(OnlineErrorMapper.DownloadFallback, true);
        }
        finally
        {
            await RefreshCacheUsageAsync();
        }
    }

    internal async Task RetryItemAsync(OnlineItemViewModel item)
    {
        if (_download.IsDownloading)
        {
            SetStatus("已有下载正在进行，请等待完成或先取消当前下载。", true);
            return;
        }
        SetStatus($"正在重试：{item.Title}…", false);
        try
        {
            var task = await _download.RetryAsync(item.Id);
            if (task is null) { SetStatus("下载任务已不存在。", true); return; }
            ApplyTaskUpdate(task);
            if (task.Status == DownloadStatus.Completed)
                SetStatus($"下载完成：{task.Title}（{MediaFormat.FormatBytes(task.FileSizeBytes)}）。", false);
            else if (task.Status == DownloadStatus.Failed)
                SetStatus(task.ErrorMessage ?? "下载失败，请重试。", true);
            else if (task.Status == DownloadStatus.Cancelled)
                SetStatus("下载已取消，可稍后重试继续下载。", false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "重试任务异常：{Task}", item.Id);
            SetStatus(OnlineErrorMapper.DownloadFallback, true);
        }
        finally
        {
            await RefreshCacheUsageAsync();
        }
    }

    internal void CancelItem(OnlineItemViewModel item)
    {
        if (string.Equals(_download.CurrentTaskId, item.Id, StringComparison.OrdinalIgnoreCase))
        {
            _download.CancelCurrentDownload();
            SetStatus("正在取消下载（已下载的临时文件会保留，稍后可继续）…", false);
        }
        else
        {
            SetStatus("该任务当前没有在下载。", false);
        }
    }

    private void CancelCurrentDownload()
    {
        if (!IsDownloadingAny)
        {
            SetStatus("当前没有正在进行的下载。", false);
            return;
        }
        _download.CancelCurrentDownload();
        SetStatus("正在取消当前下载（已下载的临时文件会保留，稍后可继续）…", false);
    }

    internal async Task RemoveItemAsync(OnlineItemViewModel item)
    {
        try
        {
            bool wasDownloading = item.IsDownloading;
            await _download.RemoveAsync(item.Id);
            ApplyTaskUpdate(new DownloadTask { Id = item.Id, InQueue = false });
            SetStatus(wasDownloading ? "已取消下载并移出队列。" : (item.IsCompleted ? "已移出队列（缓存保留，仍可命中缓存）。" : "已移出队列并清理临时文件。"), false);
            await RefreshCacheUsageAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "移除任务失败：{Task}", item.Id);
            SetStatus("移除失败：" + ex.Message, true);
        }
    }

    private async Task DownloadAllAsync()
    {
        if (IsBatchDownloading) return;
        if (_download.IsDownloading)
        {
            SetStatus("已有下载正在进行，请等待完成或先取消当前下载。", true);
            return;
        }
        if (Items.All(i => i.IsCompleted))
        {
            SetStatus("队列中的视频都已下载完成，可以直接点击「开始在线粗剪」。", false);
            return;
        }
        IsBatchDownloading = true;
        SetStatus("开始按队列顺序下载未完成的视频…", false);
        try
        {
            int completed = await _download.DownloadPendingAsync();
            var tasks = await _queue.GetQueueAsync();
            int doneTotal = tasks.Count(t => t.Status == DownloadStatus.Completed);
            int remaining = tasks.Count(t => t.Status != DownloadStatus.Completed);
            if (remaining == 0)
                SetStatus($"全部 {doneTotal} 个视频已下载完成，可以点击「开始在线粗剪」。", false);
            else
                SetStatus($"下载结束：本次成功 {completed} 个，仍有 {remaining} 个未完成（失败的任务可单独点「重试」，已取消可继续）。", true);
        }
        catch (OperationCanceledException)
        {
            SetStatus("已取消批量下载。", false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "批量下载异常");
            SetStatus(OnlineErrorMapper.DownloadFallback, true);
        }
        finally
        {
            IsBatchDownloading = false;
            await RefreshCacheUsageAsync();
        }
    }

    // ---------------- 进入粗剪 ----------------

    private async Task StartCutAsync()
    {
        if (Items.Count == 0)
        {
            SetStatus("队列还是空的：请先粘贴链接，解析并下载视频。", true);
            return;
        }
        await SaveOutputDirectoryAsync();
        await _owner.StartOnlineCutAsync();
    }

    internal async Task StartCutForItemAsync(OnlineItemViewModel item)
    {
        if (!item.CanCut)
        {
            SetStatus("这个视频还没有下载完成，下载完成后才能进入粗剪。", true);
            return;
        }
        await SaveOutputDirectoryAsync();
        await _owner.StartOnlineCutAsync(item.Id);
    }

    private async Task SaveOutputDirectoryAsync()
    {
        var dir = (OutputDirectory ?? "").Trim();
        _owner.Settings.OnlineOutputDirectory = dir;
        try { await _settings.SaveAsync(_owner.Settings); }
        catch (Exception ex) { Log.Warning(ex, "保存在线输出目录失败"); }
    }

    // ---------------- 缓存与设置 ----------------

    private void BrowseOutput()
    {
        var picked = _dialogs.PickFolder("选择在线视频导出文件夹", string.IsNullOrWhiteSpace(OutputDirectory) ? DefaultOutputDirectory : OutputDirectory);
        if (picked is null) return;
        OutputDirectory = picked;
        _owner.Settings.OnlineOutputDirectory = picked;
        _ = SaveOutputDirectoryAsync();
    }

    private async Task CleanupCacheAsync()
    {
        IsCleaningCache = true;
        try
        {
            var res = await _cache.CleanupUnusedAsync();
            SetStatus(res.DeletedFiles > 0 || res.DeletedTasks > 0
                ? $"已清理未使用缓存：释放 {MediaFormat.FormatBytes(res.FreedBytes)}（{res.DeletedFiles} 个文件）。仍被队列或粗剪项目引用的缓存不会被删除。"
                : "没有可清理的未使用缓存（仍被队列或粗剪项目引用的缓存不会被删除）。", false);
            await RefreshCacheUsageAsync();
        }
        catch (Exception ex)
        {
            SetStatus("清理缓存失败：" + ex.Message, true);
        }
        finally
        {
            IsCleaningCache = false;
        }
    }

    private async Task UpdateYtDlpAsync()
    {
        if (IsUpdatingYtDlp) return;
        IsUpdatingYtDlp = true;
        SetStatus("正在下载最新版 yt-dlp（约 15 MB），请稍候…", false);
        try
        {
            var res = await _ytdlp.UpdateAsync();
            await RefreshYtDlpAsync();
            SetStatus(res.Success
                ? $"yt-dlp 已更新到 {res.Version}（保存在本机数据目录，下次解析与下载自动使用）。"
                : "更新 yt-dlp 失败：" + res.ErrorMessage, !res.Success);
        }
        catch (Exception ex)
        {
            SetStatus("更新 yt-dlp 失败：" + ex.Message, true);
        }
        finally
        {
            IsUpdatingYtDlp = false;
        }
    }
}
