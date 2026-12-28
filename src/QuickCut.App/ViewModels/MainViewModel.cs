using System.IO;
using System.Windows;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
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

    private object _currentPage;
    private bool _isBusy;
    private ToolVersionResult _ffmpegResult = new() { Success = false, ErrorMessage = "尚未检测" };
    private bool _initialized;

    public AppSettings Settings { get; private set; } = new();
    public HomeViewModel Home { get; }
    public CutViewModel Cut { get; }

    public object CurrentPage
    {
        get => _currentPage;
        private set
        {
            if (!SetProperty(ref _currentPage, value)) return;
            OnPropertyChanged(nameof(IsCutPage));
            OnPropertyChanged(nameof(PageTitle));
            OnPropertyChanged(nameof(PageSubtitle));
        }
    }
    public bool IsCutPage => ReferenceEquals(_currentPage, Cut);
    public string PageTitle => IsCutPage ? "粗剪工作台" : "";
    public string PageSubtitle => IsCutPage
        ? (Cut.CurrentVideo is null ? "粗剪" : Cut.CurrentVideo.FileName)
        : "把看视频的时间留给判断";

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
        AppPaths paths)
    {
        _repo = repo;
        _settingsService = settingsService;
        _ffmpegTools = ffmpegTools;
        _syncService = syncService;
        _dialogs = dialogs;
        _paths = paths;

        Home = new HomeViewModel(this, dialogs, repo);
        Cut = new CutViewModel(this, repo, analyzer, exporter, playback, thumbnails, settingsService, dialogs);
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

    public bool ConfirmExitDuringExport()
        => _dialogs.Confirm("正在导出片段",
            "导出正在进行中。现在退出会中断当前片段并取消尚未开始的片段（已成功导出的文件会保留，临时文件会尽量清理）。\n\n确定要退出吗？",
            "中断导出并退出", "继续导出", danger: true);

    public void NavigateHome()
    {
        _ = Cut.DeactivateAsync();
        CurrentPage = Home;
        _ = RefreshHomeAsync();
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
            Cut.ApplySettings(Settings);
            if (!IsCutPage) await Home.RefreshAsync();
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
