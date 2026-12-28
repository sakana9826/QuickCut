using System.IO;
using System.Windows;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using QuickCut.Infrastructure;
using Serilog;

namespace QuickCut.App.ViewModels;

/// <summary>应用外壳：首页 / 粗剪页切换，设置与标签管理入口，FFmpeg 检测与启动恢复。</summary>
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
        }
    }
    public bool IsCutPage => ReferenceEquals(_currentPage, Cut);
    public bool IsOnlinePage => ReferenceEquals(_currentPage, Online);
    public string PageTitle => IsCutPage ? "粗剪工作台" : (IsOnlinePage ? "在线视频" : "");
    public string PageSubtitle => IsCutPage
        ? (Cut.CurrentVideo is null ? "粗剪" : Cut.CurrentVideo.FileName)
        : (IsOnlinePage ? "粘贴链接 → 解析 → 选清晰度 → 下载 → 进入同一套粗剪流程" : "把看视频的时间留给判断");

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
        IMediaCacheService cache)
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

        Home = new HomeViewModel(this, dialogs, repo);
        Cut = new CutViewModel(this, repo, analyzer, exporter, playback, thumbnails, settingsService, dialogs);
        Online = new OnlineViewModel(this, download, queueService, cache, ytdlp, settingsService, dialogs, paths);
        Cut.SubtitleChanged += () => OnPropertyChanged(nameof(PageSubtitle));
        _currentPage = Home;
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
            await ShowSettingsAsync();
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
            await ShowSettingsAsync();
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
        CurrentPage = Home;
        _ = RefreshHomeAsync();
        if (wasCut) _ = Online.ActivateAsync();
    }

    public async Task ShowSettingsAsync()
    {
        try
        {
            IReadOnlyList<TagPreset> presets = await _repo.GetPresetsAsync();
            var vm = new SettingsViewModel(Settings, _ffmpegTools, _dialogs, presets, _paths.RootDirectory);
            if (!_dialogs.ShowSettings(vm)) return;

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
        catch (Exception ex)
        {
            Log.Error(ex, "保存设置失败");
            _dialogs.Info("保存设置失败", ex.Message);
        }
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
