using System.IO;
using System.Windows;
using System.Windows.Input;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure;
using Serilog;

namespace QuickCut.App.ViewModels;

/// <summary>右侧抽屉当前显示的内容。</summary>
public enum AppDrawerMode { None, Settings, Tags }

/// <summary>应用外壳：首页 / 粗剪页切换，设置与标签管理抽屉，FFmpeg 检测与启动恢复。</summary>
public sealed class MainViewModel : ObservableObject
{
    private readonly IQuickCutRepository _repo;
    private readonly ISettingsService _settingsService;
    private readonly IFfmpegTools _ffmpegTools;
    private readonly ProjectSyncService _syncService;
    private readonly IDialogService _dialogs;
    private readonly AppPaths _paths;
    private readonly IMediaDownloadService _download;
    private readonly IMediaQueueService _queueService;
    private readonly IOnlineMediaResolver _resolver;
    private readonly IYtDlpTools _ytdlp;
    private readonly IMediaCacheService _cache;
    private readonly TaskBoardService _board;
    private readonly LocalTaskService _localTasks;
    private readonly VideoScanner _scanner;

    private object _currentPage;
    private bool _isBusy;
    private ToolVersionResult _ffmpegResult = new() { Success = false, ErrorMessage = "尚未检测" };
    private bool _initialized;

    public AppSettings Settings { get; private set; } = new();
    public HomeViewModel Home { get; }
    public CutViewModel Cut { get; }
    public OnlineViewModel Online { get; }

    public object CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(IsCutPage));
            OnPropertyChanged(nameof(IsOnlinePage));
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(PageSubtitle));
            RaiseNavState();
        }
    }
    public bool IsCutPage => ReferenceEquals(_currentPage, Cut);
    public bool IsOnlinePage => ReferenceEquals(_currentPage, Online);
    public string PageTitle => IsCutPage ? "粗剪工作台" : (IsOnlinePage ? "在线视频" : (Home.IsLocalScope ? "本地视频" : "我的处理任务"));
    public string PageSubtitle => IsCutPage
        ? (Cut.CurrentVideo is null ? "粗剪" : Cut.CurrentVideo.FileName)
        : (IsOnlinePage ? "在线下载与缓存"
            : (Home.IsLocalScope ? "本地文件夹任务" : "把看视频的时间留给判断"));

    public bool IsBusy
    {
        get => _isBusy;
        private set => SetProperty(ref _isBusy, value);
    }

    public MainViewModel(
        IQuickCutRepository repo,
        ISettingsService settingsService,
        IFfmpegTools ffmpegTools,
        IMediaAnalyzer analyzer,
        IClipExportService exporter,
        IVlcPlaybackService playback,
        IThumbnailService thumbnails,
        ProjectSyncService syncService,
        IDialogService dialogs,
        AppPaths paths,
        IMediaDownloadService download,
        IMediaQueueService queueService,
        IOnlineMediaResolver resolver,
        IYtDlpTools ytdlp,
        IMediaCacheService cache,
        TaskBoardService board,
        LocalTaskService localTasks,
        IWaveformService waveform,
        VideoScanner scanner)
    {
        _repo = repo;
        _settingsService = settingsService;
        _ffmpegTools = ffmpegTools;
        _syncService = syncService;
        _dialogs = dialogs;
        _paths = paths;
        _download = download;
        _queueService = queueService;
        _resolver = resolver;
        _ytdlp = ytdlp;
        _cache = cache;
        _board = board;
        _localTasks = localTasks;
        _scanner = scanner;
        ConfirmPolicy.SuppressBySettings = () => Settings.SkipConfirmDialogs;

        Home = new HomeViewModel(this, dialogs, repo, board, thumbnails);
        Cut = new CutViewModel(this, repo, analyzer, exporter, playback, thumbnails, settingsService, dialogs, localTasks, waveform);
        Online = new OnlineViewModel(this, download, queueService, cache, ytdlp, settingsService, dialogs, paths);
        Cut.SubtitleChanged += () => OnPropertyChanged(nameof(PageSubtitle));

        ToggleSidebarCommand = new RelayCommand(() => SidebarCollapsed = !SidebarCollapsed);
        NavigateHomeCommand = new RelayCommand(() => NavigateHome());
        NavigateLocalCommand = new AsyncRelayCommand(NavigateLocalAsync, onError: ex => Log.Warning(ex, "打开本地视频任务失败"));
        NavigateOnlineCommand = new AsyncRelayCommand(() => NavigateOnlineAsync(), onError: ex => Log.Warning(ex, "打开在线视频失败"));
        OpenTagManagerNavCommand = new AsyncRelayCommand(() => ShowTagManagerAsync(), onError: ex => Log.Warning(ex, "打开标签管理失败"));
        OpenSettingsNavCommand = new AsyncRelayCommand(() => ShowSettingsAsync(), onError: ex => Log.Warning(ex, "打开设置失败"));
        OpenTagManagerDrawerCommand = new AsyncRelayCommand(OpenTagManagerDrawerAsync, onError: ex => Log.Warning(ex, "打开标签管理抽屉失败"));
        OpenSettingsDrawerCommand = new AsyncRelayCommand(OpenSettingsDrawerAsync, onError: ex => Log.Warning(ex, "打开设置抽屉失败"));
        CloseDrawerCommand = new RelayCommand(CloseDrawer);

        _currentPage = Home;
    }

    // ================= 侧边栏与导航 =================

    public bool SidebarCollapsed
    {
        get => Settings.SidebarCollapsed;
        set
        {
            if (Settings.SidebarCollapsed == value) return;
            Settings.SidebarCollapsed = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SidebarExpanded));
            OnPropertyChanged(nameof(SidebarToggleGlyph));
            OnPropertyChanged(nameof(SidebarToggleTooltip));
            _ = SaveSidebarAsync();
        }
    }
    public bool SidebarExpanded => !SidebarCollapsed;
    public string SidebarToggleGlyph => SidebarCollapsed ? "\uE76C" : "\uE76B";
    public string SidebarToggleTooltip => SidebarCollapsed ? "展开侧边栏" : "收起侧边栏";

    private async Task SaveSidebarAsync()
    {
        try { await _settingsService.SaveAsync(Settings); }
        catch (Exception ex) { Log.Warning(ex, "保存侧边栏状态失败"); }
    }

    // ================= 右侧抽屉（标签管理 / 设置，不导航、不销毁当前页面）=================

    private AppDrawerMode _drawerMode = AppDrawerMode.None;
    private SettingsViewModel? _settingsDrawerViewModel;
    private TagManagerViewModel? _tagsDrawerViewModel;

    public AppDrawerMode DrawerMode
    {
        get => _drawerMode;
        private set
        {
            if (!SetProperty(ref _drawerMode, value)) return;
            OnPropertyChanged(nameof(IsDrawerOpen));
        }
    }
    public bool IsDrawerOpen => _drawerMode != AppDrawerMode.None;
    public SettingsViewModel? SettingsDrawerViewModel { get => _settingsDrawerViewModel; private set => SetProperty(ref _settingsDrawerViewModel, value); }
    public TagManagerViewModel? TagsDrawerViewModel { get => _tagsDrawerViewModel; private set => SetProperty(ref _tagsDrawerViewModel, value); }

    public async Task OpenSettingsDrawerAsync()
    {
        if (IsDrawerOpen) return;
        IReadOnlyList<TagPreset> presets = await _repo.GetPresetsAsync();
        var vm = new SettingsViewModel(Settings, _ffmpegTools, _ytdlp, _dialogs, presets, _paths.RootDirectory, OpenOnlineCacheFromSettings);
        vm.CloseRequested += async ok =>
        {
            try
            {
                if (ok) await ApplySettingsAsync(vm);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "保存设置抽屉失败");
                _dialogs.Info("保存设置失败", ex.Message);
            }
            CloseDrawer();
        };
        SettingsDrawerViewModel = vm;
        DrawerMode = AppDrawerMode.Settings;
    }

    public async Task OpenTagManagerDrawerAsync()
    {
        if (IsDrawerOpen) return;
        var vm = new TagManagerViewModel(_repo, _dialogs);
        await vm.LoadAsync();
        vm.CloseRequested += async _ =>
        {
            CloseDrawer();
            try { await Cut.RefreshTagsAsync(); }
            catch (Exception ex) { Log.Warning(ex, "刷新标签失败"); }
        };
        TagsDrawerViewModel = vm;
        DrawerMode = AppDrawerMode.Tags;
    }

    public void CloseDrawer()
    {
        if (!IsDrawerOpen) return;
        DrawerMode = AppDrawerMode.None;
        SettingsDrawerViewModel = null;
        TagsDrawerViewModel = null;
    }

    /// <summary>设置里的「在线下载与缓存」入口：关闭设置抽屉并打开在线下载队列 / 缓存管理页。</summary>
    private async void OpenOnlineCacheFromSettings()
    {
        try
        {
            CloseDrawer();
            await NavigateOnlineAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "打开在线下载与缓存失败");
        }
    }

    public bool IsHomeNavActive => ReferenceEquals(CurrentPage, Home) && Home.IsAllScope;
    public bool IsLocalNavActive => ReferenceEquals(CurrentPage, Home) && Home.IsLocalScope;
    public bool IsOnlineNavActive => IsOnlinePage;

    public RelayCommand ToggleSidebarCommand { get; }
    public RelayCommand NavigateHomeCommand { get; }
    public AsyncRelayCommand NavigateLocalCommand { get; }
    public AsyncRelayCommand NavigateOnlineCommand { get; }
    public AsyncRelayCommand OpenTagManagerNavCommand { get; }
    public AsyncRelayCommand OpenSettingsNavCommand { get; }
    public ICommand OpenTagManagerDrawerCommand { get; private set; }
    public ICommand OpenSettingsDrawerCommand { get; private set; }
    public ICommand CloseDrawerCommand { get; private set; }

    private void RaiseNavState()
    {
        OnPropertyChanged(nameof(IsHomeNavActive));
        OnPropertyChanged(nameof(IsLocalNavActive));
        OnPropertyChanged(nameof(IsOnlineNavActive));
    }

    public string DataDirectory => _paths.RootDirectory;
    public bool IsInitialized { get; private set; }

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            await _repo.InitializeAsync();
            Settings = await _settingsService.LoadAsync();
            ThemeManager.Apply(Settings.Theme);
            _ffmpegTools.Configure(Settings.FfmpegPath, Settings.FfprobePath);
            _ffmpegResult = await _ffmpegTools.DetectAsync(Settings.FfmpegPath, Settings.FfprobePath);
            ApplyFfmpegResultToHome();
            ApplyOnlineTools();

            // 上次异常退出时滞留在“正在粗剪 / 正在导出”的本地任务 → 统一回落为「已暂停」，可继续处理
            try
            {
                var stale = await _board.RecoverStaleTasksAsync();
                if (stale > 0) Log.Information("任务恢复：{Count} 个任务从运行中状态回落为已暂停", stale);
            }
            catch (Exception ex) { Log.Warning(ex, "恢复任务状态失败"); }

            // 上次异常退出时滞留在“正在导出”的片段 → 一律标记为失败，绝不当作成功
            var recovered = await _repo.RecoverInterruptedExportsAsync(DateTimeOffset.Now, "上次导出被意外中断，未完成的导出已标记为失败，可重新导出。");
            if (recovered.Count > 0)
            {
                Log.Warning("恢复了 {Count} 个被中断的导出片段", recovered.Count);
                Home.RecoveryNotice = $"上次导出意外中断：{recovered.Count} 个片段（" +
                                      string.Join("、", recovered.Take(6).Select(c => $"#{c.Number:000}")) +
                                      (recovered.Count > 6 ? " 等" : "") +
                                      "）已标记为「导出失败」，可在粗剪页重新导出；已成功导出的文件未被改动。";
            }
            await Home.RefreshAsync();

            // 在线下载模块：启动恢复（中断任务标记为可重试、已完成但文件丢失的置为失败），再恢复队列显示
            try
            {
                var affected = await _download.RecoverAsync();
                if (affected > 0) Log.Warning("在线下载恢复：{Count} 个任务状态已修正", affected);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "在线下载启动恢复失败");
            }
            await Online.ActivateAsync();
            IsInitialized = true;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "启动初始化失败");
            Home.SetError("启动初始化失败：" + ex.Message);
            IsInitialized = true;
        }
    }

    private void ApplyFfmpegResultToHome()
    {
        if (_ffmpegResult.Success)
        {
            string src = _ffmpegResult.IsBundled ? "内置" : "已找到";
            Home.SetFfmpegStatus($"{src} · {_ffmpegResult.Summary}", true);
        }
        else
        {
            Home.SetFfmpegStatus("FFmpeg / FFprobe 不可用：" + _ffmpegResult.ErrorMessage, false);
        }
    }

    public async Task<bool> RedetectFfmpegAsync()
    {
        _ffmpegResult = await _ffmpegTools.DetectAsync(Settings.FfmpegPath, Settings.FfprobePath);
        ApplyFfmpegResultToHome();
        return _ffmpegResult.Success;
    }

    public async Task RefreshHomeAsync()
    {
        try
        {
            _ffmpegTools.Configure(Settings.FfmpegPath, Settings.FfprobePath);
            _ffmpegResult = await _ffmpegTools.DetectAsync(Settings.FfmpegPath, Settings.FfprobePath);
            ApplyFfmpegResultToHome();
            await Home.RefreshAsync();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "刷新首页失败");
        }
    }

    public async Task StartCutAsync()
    {
        if (IsBusy) return;
        Home.ClearError();

        string inputRaw = Home.InputDirectory ?? "";
        string outputRaw = Home.OutputDirectory ?? "";
        if (string.IsNullOrWhiteSpace(inputRaw)) { Home.SetError("请先选择输入文件夹（放原视频的文件夹）。"); return; }
        if (string.IsNullOrWhiteSpace(outputRaw)) { Home.SetError("请先选择输出文件夹（导出的片段会统一放在这里）。"); return; }

        string input, output;
        try
        {
            input = PathSafety.NormalizeDirectory(inputRaw);
            output = PathSafety.NormalizeDirectory(outputRaw);
        }
        catch (Exception ex)
        {
            Home.SetError("文件夹路径无效：" + ex.Message);
            return;
        }

        var check = PathSafety.ValidateInputOutput(input, output);
        if (!check.IsValid) { Home.SetError(check.Message); return; }
        if (!Directory.Exists(input)) { Home.SetError("输入文件夹不存在：" + input); return; }

        if (!_ffmpegResult.Success)
        {
            Home.SetError("FFmpeg / FFprobe 不可用：" + _ffmpegResult.ErrorMessage + " 请先在「设置」中指定路径并检测。");
            await OpenSettingsDrawerAsync();
            return;
        }

        IsBusy = true;
        Home.IsBusy = true;
        try
        {
            Settings.RecursiveScan = Home.Recursive;
            Settings.DefaultInputDirectory = input;
            Settings.DefaultOutputDirectory = output;
            try { await _settingsService.SaveAsync(Settings); }
            catch (Exception ex) { Log.Warning(ex, "保存设置失败"); }

            var sync = await _syncService.SyncAsync(input, output, Home.Recursive);
            if (sync.Videos.Count == 0)
            {
                Home.SetError("输入文件夹里没有找到支持的视频（MP4 / MOV / MKV / AVI）。" +
                              (Home.Recursive ? "" : "如果视频在子文件夹里，请勾选「递归扫描子文件夹」。"));
                return;
            }
            if (sync.AddedCount > 0 || sync.RemovedCount > 0)
                Log.Information("项目同步：新增 {Added}，移除 {Removed}，共 {Total}", sync.AddedCount, sync.RemovedCount, sync.Videos.Count);

            // 旧版单一本地项目流程：不关联 tasks 表任务
            Cut.CurrentTaskId = null;
            Cut.NextVideoProvider = null;
            // 先切到粗剪页并等预览控件（VideoView）加载完成，再加载视频开始播放：
            // libvlc 只在播放开始前读取一次窗口句柄，顺序反了视频会跑到独立窗口里。
            CurrentPage = Cut;
            OnPropertyChanged(nameof(PageSubtitle));
            await Cut.WaitForViewReadyAsync();
            await Cut.LoadAsync(sync.Project, sync.Videos, Settings);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "开始粗剪失败");
            Home.SetError("无法开始粗剪：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Home.IsBusy = false;
        }
    }

    // ================= 在线视频模块接入 =================

    /// <summary>把设置里的 yt-dlp 路径、Cookie、代理与 FFmpeg 目录推给在线解析器与工具模块。</summary>
    public void ApplyOnlineTools()
    {
        try
        {
            _ytdlp.Configure(Settings.YtDlpPath);
            string ffmpegDir = "";
            try { ffmpegDir = Path.GetDirectoryName(_ffmpegTools.FfmpegPath ?? "") ?? ""; } catch { ffmpegDir = ""; }
            _resolver.Configure(new OnlineToolOptions
            {
                YtDlpPath = Settings.YtDlpPath,
                CookieBrowser = Settings.CookieBrowser,
                CookieFile = Settings.CookieFile,
                FfmpegDirectory = ffmpegDir,
                ProxyUrl = Settings.ProxyUrl
            });
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "应用在线工具设置失败");
        }
    }

    public async Task NavigateOnlineAsync()
    {
        Home.ClearError();
        if (IsCutPage) await Cut.DeactivateAsync();
        CurrentPage = Online;
        await Online.ActivateAsync();
    }

    /// <summary>侧边栏「本地视频」：回到首页并只显示本地文件夹任务。</summary>
    public async Task NavigateLocalAsync()
    {
        Home.ClearError();
        if (IsCutPage)
        {
            Cut.NextVideoProvider = null;
            await Cut.DeactivateAsync();
        }
        Home.SetScope(HomeScope.Local);
        CurrentPage = Home;
        await RefreshHomeAsync();
        RaiseNavState();
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
    }

    /// <summary>
    /// 开始在线粗剪：把已下载完成的在线视频整理成统一本地媒体任务，交给现有粗剪引擎。
    /// 如果队列里还没有已下载的视频，自动先下载队列中的第一个视频。
    /// </summary>
    public async Task StartOnlineCutAsync(string? preferredTaskId = null)
    {
        if (IsBusy) return;
        Online.SetStatus("", false);

        if (!_ffmpegResult.Success)
        {
            Online.SetStatus("FFmpeg / FFprobe 不可用：" + _ffmpegResult.ErrorMessage + " 请先在「设置」中指定路径并检测。", true);
            await OpenSettingsDrawerAsync();
            return;
        }

        string outputRaw = string.IsNullOrWhiteSpace(Online.OutputDirectory) ? Online.DefaultOutputDirectory : Online.OutputDirectory;
        string output;
        try
        {
            output = PathSafety.NormalizeDirectory(outputRaw);
        }
        catch (Exception ex)
        {
            Online.SetStatus("输出文件夹路径无效：" + ex.Message, true);
            return;
        }
        if (_paths.IsInsideCache(output))
        {
            Online.SetStatus("在线视频的输出文件夹不能放在下载缓存目录里，请换一个文件夹。", true);
            return;
        }
        var inputDir = _paths.CacheDownloadsDirectory;
        var check = PathSafety.ValidateInputOutput(inputDir, output);
        if (!check.IsValid)
        {
            Online.SetStatus("输出文件夹不可用：" + check.Message, true);
            return;
        }

        IsBusy = true;
        try
        {
            var videos = await _queueService.BuildOnlineCutVideosAsync();
            if (videos.Count == 0)
            {
                var queue = await _queueService.GetQueueAsync();
                var first = queue.FirstOrDefault(t => t.InQueue);
                if (first is null)
                {
                    Online.SetStatus("队列里还没有在线视频：请先粘贴视频链接，解析并加入队列。", true);
                    return;
                }
                Online.SetStatus($"队列中还没有已下载的视频，正在下载第一个：{first.Title}…", false);
                var task = await _download.DownloadTaskAsync(first.Id);
                if (task is null || task.Status != DownloadStatus.Completed)
                {
                    Online.SetStatus(task?.ErrorMessage ?? "第一个视频下载失败，请在下载队列中重试。", true);
                    return;
                }
                videos = await _queueService.BuildOnlineCutVideosAsync();
            }
            if (videos.Count == 0)
            {
                Online.SetStatus("没有可进入粗剪的在线视频。", true);
                return;
            }

            Directory.CreateDirectory(output);
            Settings.OnlineOutputDirectory = output;
            try { await _settingsService.SaveAsync(Settings); } catch (Exception ex) { Log.Warning(ex, "保存在线输出目录失败"); }

            var existingProject = await _repo.GetProjectAsync();
            var availableIds = videos.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? currentId = null;
            if (!string.IsNullOrWhiteSpace(preferredTaskId))
                currentId = videos.FirstOrDefault(v => string.Equals(v.OnlineTaskId, preferredTaskId, StringComparison.OrdinalIgnoreCase))?.Id;
            if (currentId is null && !string.IsNullOrWhiteSpace(existingProject.CurrentVideoId) && availableIds.Contains(existingProject.CurrentVideoId))
                currentId = existingProject.CurrentVideoId;

            var project = new ProjectState
            {
                InputDirectory = inputDir,
                OutputDirectory = output,
                CurrentVideoId = currentId,
                UpdatedAt = DateTimeOffset.Now
            };

            // 与本地粗剪完全一致：切换页面 → 等预览控件就绪 → LoadAsync（后续播放/打点/标签/命名/导出全部复用）
            Cut.CurrentTaskId = null;
            Cut.NextVideoProvider = GetNextOnlineVideoAsync;
            CurrentPage = Cut;
            await Cut.WaitForViewReadyAsync();
            await Cut.LoadAsync(project, videos, Settings);
            Online.SetStatus($"已进入粗剪：共 {videos.Count} 个已下载的在线视频，后续会按队列顺序自动加载下一个（未下载则先下载）。", false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "开始在线粗剪失败");
            Cut.NextVideoProvider = null;
            Online.SetStatus("无法开始在线粗剪：" + ex.Message, true);
            if (!IsCutPage) CurrentPage = Online;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 粗剪完当前在线视频后，按队列顺序取下一个：已下载直接进入；未下载则先下载再进入。
    /// </summary>
    private async Task<VideoItem?> GetNextOnlineVideoAsync(Action<string> report)
    {
        void Report(string msg)
        {
            try
            {
                if (Application.Current?.Dispatcher is { } d)
                {
                    if (d.CheckAccess()) report(msg);
                    else d.BeginInvoke(new Action(() => report(msg)));
                }
            }
            catch { /* UI 已关闭时忽略 */ }
        }

        try
        {
            var queue = await _queueService.GetQueueAsync();
            var processed = Cut.OnlineTaskIds.ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var task in queue)
            {
                if (processed.Contains(task.Id)) continue;

                if (task.Status == DownloadStatus.Completed && !string.IsNullOrWhiteSpace(task.FilePath) && File.Exists(task.FilePath))
                {
                    var all = await _queueService.BuildOnlineCutVideosAsync();
                    var ready = all.FirstOrDefault(v => string.Equals(v.OnlineTaskId, task.Id, StringComparison.OrdinalIgnoreCase));
                    if (ready is not null) return ready;
                }

                Report($"正在下载下一个视频：{task.Title}…");
                Action<DownloadTask> handler = t =>
                {
                    if (t.Id == task.Id && t.IsDownloading)
                        Report($"正在下载：{task.Title} {t.ProgressPercent:0}% · {t.Phase}");
                };
                _download.TaskChanged += handler;
                DownloadTask? updated;
                try
                {
                    updated = await _download.DownloadTaskAsync(task.Id);
                }
                finally
                {
                    _download.TaskChanged -= handler;
                }

                if (updated is { Status: DownloadStatus.Completed })
                {
                    var all = await _queueService.BuildOnlineCutVideosAsync();
                    var ready = all.FirstOrDefault(v => string.Equals(v.OnlineTaskId, task.Id, StringComparison.OrdinalIgnoreCase));
                    if (ready is not null)
                    {
                        Report($"「{task.Title}」下载完成，正在进入粗剪…");
                        return ready;
                    }
                    Report("视频已下载但未能创建素材记录，跳过该视频。");
                }
                else if (updated is { Status: DownloadStatus.Cancelled })
                {
                    Report("下一个视频的下载已取消，可稍后在「在线视频」页继续。");
                    return null;
                }
                else
                {
                    Report(updated?.ErrorMessage ?? "下一个视频下载失败，继续尝试后面的视频…");
                }
                processed.Add(task.Id);
            }
            return null;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "获取下一个在线视频失败");
            Report("获取下一个视频失败：" + ex.Message);
            return null;
        }
    }

    public bool ConfirmExitDuringExport()
        => _dialogs.Confirm("正在导出片段",
            "导出正在进行中。现在退出会中断当前片段并取消尚未开始的片段（已成功导出的文件会保留，临时文件会尽量清理）。\n\n确定要退出吗？",
            "中断导出并退出", "继续导出", danger: true);

    public void NavigateHome()
    {
        bool wasCut = IsCutPage;
        if (wasCut)
        {
            Cut.NextVideoProvider = null;
            _ = Cut.DeactivateAsync();
        }
        Home.SetScope(HomeScope.All);
        CurrentPage = Home;
        _ = RefreshHomeAsync();
        if (wasCut) _ = Online.ActivateAsync();
        RaiseNavState();
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
    }

    // ================= 统一任务列表：新建 / 继续 / 放弃 / 删除 =================

    /// <summary>唯一的主要任务创建入口：两步式弹窗，先选来源再填对应配置。</summary>
    public async Task NewTaskAsync(string? source = null)
    {
        if (IsBusy) return;
        Home.ClearError();
        var vm = new NewTaskDialogViewModel(this, _dialogs, _scanner, _resolver, source);
        _dialogs.ShowNewTask(vm);
        await RefreshHomeAsync();
    }

    /// <summary>创建（或复用）本地文件夹任务并同步视频；复用 LocalTaskService，不重复扫描逻辑。</summary>
    public async Task<(bool Ok, string Error, ProjectTask? Task, IReadOnlyList<VideoItem>? Videos)> CreateLocalTaskAsync(
        string inputRaw, string outputRaw, bool recursive)
    {
        if (IsBusy) return (false, "已有任务正在处理，请稍候。", null, null);
        Home.ClearError();

        string input, output;
        try
        {
            input = PathSafety.NormalizeDirectory(inputRaw);
            output = PathSafety.NormalizeDirectory(outputRaw);
        }
        catch (Exception ex) { return (false, "文件夹路径无效：" + ex.Message, null, null); }
        var check = PathSafety.ValidateInputOutput(input, output);
        if (!check.IsValid) return (false, check.Message, null, null);
        if (!Directory.Exists(input)) return (false, "输入文件夹不存在：" + input, null, null);
        if (!_ffmpegResult.Success)
            return (false, "FFmpeg / FFprobe 不可用：" + _ffmpegResult.ErrorMessage + " 请先在「设置」中指定路径并检测。", null, null);

        IsBusy = true;
        Home.IsBusy = true;
        try
        {
            Settings.DefaultInputDirectory = input;
            Settings.DefaultOutputDirectory = output;
            Settings.RecursiveScan = recursive;
            try { await _settingsService.SaveAsync(Settings); }
            catch (Exception ex) { Log.Warning(ex, "保存设置失败"); }

            var task = await _localTasks.EnsureTaskAsync(input, output, recursive);
            var sync = await _localTasks.SyncTaskAsync(task);
            if (sync.Videos.Count == 0)
                return (false, "输入文件夹里没有找到支持的视频（MP4 / MOV / MKV / AVI）。" +
                               (recursive ? "" : "如果视频在子文件夹里，可在「设置」勾选「递归扫描子文件夹」。"), null, null);
            Log.Information("本地任务同步：{Task} 新增 {Added}，移除 {Removed}，共 {Total}", task.Name, sync.AddedCount, sync.RemovedCount, sync.Videos.Count);
            await RefreshHomeAsync();
            return (true, "", sync.Task, sync.Videos);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "创建本地任务失败");
            return (false, "无法创建本地任务：" + ex.Message, null, null);
        }
        finally
        {
            IsBusy = false;
            Home.IsBusy = false;
        }
    }

    /// <summary>通过统一入口创建在线视频 / 仅音频任务；复用现有解析、下载与缓存服务。</summary>
    public async Task<(bool Ok, string Error)> CreateOnlineTaskAsync(string url, MediaMode mode, string audioFormat, MediaFormat? format)
    {
        if (IsBusy) return (false, "已有任务正在处理，请稍候。");
        try
        {
            var result = await _download.AddUrlAsync(url, mode, audioFormat);
            if (mode == MediaMode.Video && format is not null &&
                !string.IsNullOrWhiteSpace(format.Id) && !string.Equals(format.Id, "best", StringComparison.OrdinalIgnoreCase))
            {
                await _download.SetFormatAsync(result.Task.Id, format);
            }
            // 同步在线队列视图（不切换当前页面），并刷新首页统一任务列表
            await Online.ActivateAsync();
            await RefreshHomeAsync();
            return (true, result.Message);
        }
        catch (OnlineMediaException ex)
        {
            Log.Warning("新建在线任务解析失败：{Message}", ex.Message);
            return (false, ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "新建在线任务失败");
            return (false, OnlineErrorMapper.ParseFallback);
        }
    }

    /// <summary>「新建本地任务」：选择输入文件夹（复用上次输出目录，必要时再选输出文件夹）→ 建任务 → 扫描 → 进入粗剪。</summary>
    public async Task NewLocalTaskAsync()
    {
        if (IsBusy) return;
        Home.ClearError();

        string? input = _dialogs.PickFolder("选择输入文件夹（放原视频）", Home.InputDirectory);
        if (string.IsNullOrWhiteSpace(input)) return;

        string output = Home.OutputDirectory ?? "";
        if (string.IsNullOrWhiteSpace(output))
        {
            try
            {
                var parent = Path.GetDirectoryName(input.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parent)) output = Path.Combine(parent, "QuickCut导出");
            }
            catch { output = ""; }
            string? picked = _dialogs.PickFolder("选择输出文件夹（统一存放导出片段）", output);
            if (string.IsNullOrWhiteSpace(picked)) return;
            output = picked;
        }

        await StartLocalTaskAsync(input, output, Settings.RecursiveScan);
    }

    /// <summary>创建/复用本地文件夹任务并进入粗剪（扫描文件夹，保留已有进度与片段）。</summary>
    public async Task StartLocalTaskAsync(string inputRaw, string outputRaw, bool recursive)
    {
        var (ok, error, task, videos) = await CreateLocalTaskAsync(inputRaw, outputRaw, recursive);
        if (!ok || task is null || videos is null)
        {
            Home.SetError(string.IsNullOrEmpty(error) ? "无法开始本地任务。" : error);
            return;
        }
        await EnterCutForTaskAsync(task, videos);
    }

    /// <summary>把本地文件夹任务装载进粗剪页：恢复当前视频 / 播放位置 / 未导出片段。</summary>
    private async Task EnterCutForTaskAsync(ProjectTask task, IReadOnlyList<VideoItem> videos)
    {
        task.LastAccessedAt = DateTimeOffset.Now;
        task.Status = task.Status == ProjectTaskStatus.Completed || task.Status == ProjectTaskStatus.ExportFailed
            ? task.Status
            : ProjectTaskStatus.Cutting;
        await _repo.UpsertTaskAsync(task);

        var project = new ProjectState
        {
            InputDirectory = task.Source,
            OutputDirectory = task.OutputDirectory,
            CurrentVideoId = task.CurrentItemId,
            UpdatedAt = DateTimeOffset.Now
        };
        try { await _repo.SaveProjectAsync(project); } catch (Exception ex) { Log.Warning(ex, "保存项目状态失败"); }

        Cut.CurrentTaskId = task.Id;
        Cut.NextVideoProvider = null;
        CurrentPage = Cut;
        OnPropertyChanged(nameof(PageSubtitle));
        await Cut.WaitForViewReadyAsync();
        await Cut.LoadAsync(project, videos, Settings);
    }

    /// <summary>首页任务卡片「继续处理 / 查看」。</summary>
    public async Task ContinueTaskAsync(TaskCardViewModel card)
    {
        if (IsBusy) return;
        var item = card.Item;
        Home.ClearError();
        if (item.IsLegacy)
        {
            await StartCutAsync();
            return;
        }
        if (item.IsOnline)
        {
            // 直接按该在线任务的 ID 恢复下载/粗剪状态，不导航到独立在线页，不串用其它任务
            await Online.ActivateAsync();
            await StartOnlineCutAsync(item.OnlineTaskId);
            return;
        }

        if (!_ffmpegResult.Success)
        {
            Home.SetError("FFmpeg / FFprobe 不可用：" + _ffmpegResult.ErrorMessage + " 请先在「设置」中指定路径并检测。");
            await OpenSettingsDrawerAsync();
            return;
        }

        IsBusy = true;
        Home.IsBusy = true;
        try
        {
            var task = await _repo.GetTaskAsync(item.Id);
            if (task is null) { await RefreshHomeAsync(); return; }
            if (!Directory.Exists(task.Source))
            {
                Home.SetError($"任务「{task.Name}」的输入文件夹已不存在：{task.Source}");
                return;
            }
            var sync = await _localTasks.SyncTaskAsync(task);
            if (sync.Videos.Count == 0)
            {
                Home.SetError($"任务「{task.Name}」的输入文件夹里没有找到支持的视频。");
                await RefreshHomeAsync();
                return;
            }
            await EnterCutForTaskAsync(sync.Task, sync.Videos);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "继续本地任务失败");
            Home.SetError("无法继续任务：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Home.IsBusy = false;
        }
    }

    /// <summary>首页任务卡片「放弃任务」：二次确认后放弃整个任务（保留原始文件与已导出文件）。</summary>
    public async Task AbandonTaskAsync(TaskCardViewModel card)
    {
        if (IsBusy) return;
        var item = card.Item;
        string message = item.IsOnline
            ? "确定放弃该在线任务吗？该任务将从处理队列中移除，未导出的片段将一并放弃。\n\n已成功导出的片段与磁盘文件会保留；原始下载缓存会在不再被其他任务引用时释放。"
            : "确定放弃该任务吗？任务内未导出的片段与未完成的视频会从队列中移除。\n\n原始视频文件与已成功导出的片段（及其记录）会保留。";
        if (!_dialogs.Confirm("放弃任务？", message, "确认放弃", "取消", danger: true)) return;

        IsBusy = true;
        Home.IsBusy = true;
        try
        {
            if (item.IsOnline)
            {
                await AbandonOnlineTaskAsync(item.OnlineTaskId ?? item.Id);
            }
            else if (!item.IsLegacy)
            {
                var (kept, removed) = await _localTasks.AbandonTaskAsync(item.Id);
                Log.Information("放弃本地任务 {Task}：移除 {Removed} 个未完成视频，保留 {Kept} 个已导出片段", item.Title, removed, kept);
            }
            await RefreshHomeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "放弃任务失败");
            Home.SetError("放弃任务失败：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Home.IsBusy = false;
        }
    }

    /// <summary>放弃一个在线任务：移出队列并释放缓存引用；删除未导出片段记录；保留已导出片段记录与文件。</summary>
    private async Task AbandonOnlineTaskAsync(string taskId)
    {
        DownloadTask? task = null;
        try { task = await _download.GetTaskAsync(taskId); } catch (Exception ex) { Log.Warning(ex, "读取在线任务失败"); }
        string? videoId = task?.SourceVideoId;
        if (videoId is null && !string.IsNullOrWhiteSpace(task?.FilePath))
        {
            var byPath = await _repo.GetVideoByPathAsync(task!.FilePath!);
            videoId = byPath?.Id;
        }
        if (!string.IsNullOrWhiteSpace(videoId))
        {
            var clips = await _repo.GetClipsAsync(videoId!, CancellationToken.None);
            var exported = clips.Where(c => c.ExportStatus == ClipExportStatus.Exported).ToList();
            foreach (var clip in clips.Where(c => c.ExportStatus != ClipExportStatus.Exported))
            {
                await _repo.DeleteClipAsync(clip.Id);
                if (!string.IsNullOrEmpty(clip.ThumbnailPath))
                {
                    try { if (File.Exists(clip.ThumbnailPath)) File.Delete(clip.ThumbnailPath); } catch { /* 忽略 */ }
                }
            }
            if (exported.Count == 0)
                await _repo.DeleteVideosAsync(new[] { videoId! });
            else
            {
                var video = await _repo.GetVideoAsync(videoId!);
                if (video is not null)
                {
                    video.Status = VideoStatus.Completed;
                    video.InPointMs = null;
                    video.OutPointMs = null;
                    video.ErrorMessage = null;
                    video.UpdatedAt = DateTimeOffset.Now;
                    await _repo.UpdateVideoAsync(video);
                }
            }
        }
        // 移出队列（已完成任务保留缓存文件；未完成任务清理其缓存目录），缓存清理服务会保护仍被其他任务 / 视频引用的文件
        await _download.RemoveAsync(taskId);
    }

    /// <summary>粗剪页「放弃当前视频」时调用：在线任务释放缓存引用（移出队列，不误删仍被引用的缓存）。</summary>
    public async Task ReleaseOnlineTaskAsync(string onlineTaskId)
    {
        try { await _download.RemoveAsync(onlineTaskId); }
        catch (Exception ex) { Log.Warning(ex, "释放在线任务失败 {Task}", onlineTaskId); }
    }

    /// <summary>首页任务卡片「删除任务 / 删除记录 / 清除项目」：只删除数据库记录，不删除任何磁盘文件。</summary>
    public async Task DeleteTaskAsync(TaskCardViewModel card)
    {
        if (IsBusy) return;
        var item = card.Item;
        string message = "确定删除该任务的记录吗？\n\n只会移除任务与片段记录，不会删除原始视频、已导出的片段文件或下载缓存文件。";
        if (item.IsLegacy) message = "确定清除旧版本地项目的记录吗？\n\n只会移除数据库中的视频与片段记录，不会删除原始视频与已导出的文件。";
        if (!_dialogs.Confirm("删除任务记录？", message, "删除记录", "取消", danger: true)) return;

        IsBusy = true;
        Home.IsBusy = true;
        try
        {
            if (item.IsLegacy)
            {
                var project = await _repo.GetProjectAsync();
                await _repo.ResetProjectDataAsync(project.InputDirectory, project.OutputDirectory);
            }
            else if (item.IsOnline)
            {
                var taskId = item.OnlineTaskId ?? item.Id;
                string? videoId = null;
                try
                {
                    var t = await _download.GetTaskAsync(taskId);
                    videoId = t?.SourceVideoId;
                    if (videoId is null && !string.IsNullOrWhiteSpace(t?.FilePath))
                        videoId = (await _repo.GetVideoByPathAsync(t!.FilePath!))?.Id;
                }
                catch (Exception ex) { Log.Warning(ex, "读取在线任务失败"); }
                await _download.RemoveAsync(taskId);
                if (!string.IsNullOrWhiteSpace(videoId)) await _repo.DeleteVideosAsync(new[] { videoId! });
            }
            else
            {
                await _repo.DeleteTaskAsync(item.Id);
            }
            await RefreshHomeAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "删除任务失败");
            Home.SetError("删除任务失败：" + ex.Message);
        }
        finally
        {
            IsBusy = false;
            Home.IsBusy = false;
        }
    }

    public async Task ShowSettingsAsync()
    {
        try
        {
            IReadOnlyList<TagPreset> presets = await _repo.GetPresetsAsync();
            var vm = new SettingsViewModel(Settings, _ffmpegTools, _ytdlp, _dialogs, presets, _paths.RootDirectory, OpenOnlineCacheFromSettings);
            if (!_dialogs.ShowSettings(vm)) return;
            await ApplySettingsAsync(vm);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存设置失败");
            _dialogs.Info("保存设置失败", ex.Message);
        }
    }

    /// <summary>设置保存后的统一生效路径（模态设置窗与右侧设置抽屉共用）。</summary>
    private async Task ApplySettingsAsync(SettingsViewModel vm)
    {
        Settings = vm.BuildResult();
        SettingsService.Normalize(Settings);
        await _settingsService.SaveAsync(Settings);
        ThemeManager.Apply(Settings.Theme);
        _ffmpegTools.Configure(Settings.FfmpegPath, Settings.FfprobePath);
        _ffmpegResult = await _ffmpegTools.DetectAsync(Settings.FfmpegPath, Settings.FfprobePath);
        ApplyFfmpegResultToHome();
        ApplyOnlineTools();
        Cut.ApplySettings(Settings);
        if (!IsCutPage) await Home.RefreshAsync();
        await Online.OnSettingsChangedAsync();
    }

    public async Task ShowTagManagerAsync()
    {
        try
        {
            var vm = new TagManagerViewModel(_repo, _dialogs);
            await vm.LoadAsync();
            if (_dialogs.ShowTagManager(vm))
            {
                await Cut.RefreshTagsAsync();
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "标签管理失败");
            _dialogs.Info("标签管理失败", ex.Message);
        }
    }
}
