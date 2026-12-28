using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public sealed class HomeViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly IDialogService _dialogs;
    private readonly IQuickCutRepository _repo;

    private string _inputDirectory = "";
    private string _outputDirectory = "";
    private bool _recursive;
    private bool _isBusy;
    private string _errorMessage = "";
    private int _totalCount;
    private int _pendingCount;
    private int _processedCount;
    private int _inProgressCount;
    private int _clipCount;
    private int _exportedClipCount;
    private string _lastProgressText = "";
    private double _progressPercent;
    private string _recoveryNotice = "";

    public HomeViewModel(MainViewModel owner, IDialogService dialogs, IQuickCutRepository repo)
    {
        _owner = owner;
        _dialogs = dialogs;
        _repo = repo;

        BrowseInputCommand = new RelayCommand(BrowseInput);
        BrowseOutputCommand = new RelayCommand(BrowseOutput);
        StartCommand = new AsyncRelayCommand(() => _owner.StartCutAsync(), () => !IsBusy, ex => SetError("无法开始：" + ex.Message));
        OpenSettingsCommand = new AsyncRelayCommand(() => _owner.ShowSettingsAsync(), onError: ex => SetError("打开设置失败：" + ex.Message));
        OnlineEntryCommand = new AsyncRelayCommand(() => _owner.NavigateOnlineAsync(), () => !IsBusy, ex => SetError("无法打开在线视频：" + ex.Message));
        LocalEntryCommand = new RelayCommand(EnterLocalCut, () => !IsBusy);
        OpenTagManagerCommand = new AsyncRelayCommand(() => _owner.ShowTagManagerAsync(), onError: ex => SetError("打开标签管理失败：" + ex.Message));
        RefreshFfmpegCommand = new AsyncRelayCommand(() => _owner.RedetectFfmpegAsync(), onError: ex => _owner.Home.SetFfmpegStatus("检测失败：" + ex.Message, false));
    }

    public string InputDirectory
    {
        get => _inputDirectory;
        set { if (SetProperty(ref _inputDirectory, value ?? "")) { ClearError(); OnPropertyChanged(nameof(StartHint)); } }
    }

    public string OutputDirectory
    {
        get => _outputDirectory;
        set { if (SetProperty(ref _outputDirectory, value ?? "")) { ClearError(); OnPropertyChanged(nameof(StartHint)); } }
    }

    public bool Recursive
    {
        get => _recursive;
        set { if (SetProperty(ref _recursive, value)) { ClearError(); OnPropertyChanged(nameof(StartHint)); } }
    }

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(StartButtonText));
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set { if (SetProperty(ref _errorMessage, value)) OnPropertyChanged(nameof(HasError)); }
    }
    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public string RecoveryNotice
    {
        get => _recoveryNotice;
        set { if (SetProperty(ref _recoveryNotice, value)) OnPropertyChanged(nameof(HasRecoveryNotice)); }
    }
    public bool HasRecoveryNotice => !string.IsNullOrEmpty(_recoveryNotice);

    public int TotalCount { get => _totalCount; private set { if (SetProperty(ref _totalCount, value)) OnPropertyChanged(nameof(HasProject)); } }
    public bool HasProject => _totalCount > 0;
    public int PendingCount { get => _pendingCount; private set => SetProperty(ref _pendingCount, value); }
    public int ProcessedCount { get => _processedCount; private set => SetProperty(ref _processedCount, value); }
    public int InProgressCount { get => _inProgressCount; private set { if (SetProperty(ref _inProgressCount, value)) OnPropertyChanged(nameof(InProgressText)); } }
    public string InProgressText => _inProgressCount > 0 ? $"其中 {_inProgressCount} 个粗剪中" : "没有进行中的视频";
    public int ClipCount { get => _clipCount; private set => SetProperty(ref _clipCount, value); }
    public int ExportedClipCount { get => _exportedClipCount; private set { if (SetProperty(ref _exportedClipCount, value)) OnPropertyChanged(nameof(ClipSummaryText)); } }
    public string ClipSummaryText => _clipCount == 0 ? "还没有确认任何片段" : $"共 {_clipCount} 个片段 · 已导出 {_exportedClipCount} 个";
    public string LastProgressText { get => _lastProgressText; private set => SetProperty(ref _lastProgressText, value); }
    public double ProgressPercent { get => _progressPercent; private set => SetProperty(ref _progressPercent, value); }

    public string StartButtonText => IsBusy ? "正在准备…" : (ProcessedCount > 0 && ProcessedCount < TotalCount ? "继续粗剪" : "开始粗剪");

    public string StartHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(InputDirectory)) return "先选择放原视频的输入文件夹";
            if (string.IsNullOrWhiteSpace(OutputDirectory)) return "再选择统一存放导出片段的输出文件夹";
            return Recursive ? "将扫描输入文件夹及其所有子文件夹" : "只扫描输入文件夹第一层（不递归）";
        }
    }

    // FFmpeg 状态（由 MainViewModel 推送）
    private string _ffmpegText = "正在检测 FFmpeg…";
    private bool _ffmpegOk;
    public string FfmpegText { get => _ffmpegText; private set => SetProperty(ref _ffmpegText, value); }
    public bool FfmpegOk { get => _ffmpegOk; private set => SetProperty(ref _ffmpegOk, value); }

    public RelayCommand BrowseInputCommand { get; }
    public RelayCommand BrowseOutputCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand OpenSettingsCommand { get; }
    public AsyncRelayCommand OnlineEntryCommand { get; }
    public RelayCommand LocalEntryCommand { get; }
    public AsyncRelayCommand OpenTagManagerCommand { get; }
    public AsyncRelayCommand RefreshFfmpegCommand { get; }

    public void SetFfmpegStatus(string text, bool ok)
    {
        FfmpegOk = ok;
        FfmpegText = text;
    }

    public void SetError(string message) => ErrorMessage = message;
    public void ClearError() => ErrorMessage = "";

    /// <summary>首页「本地视频粗剪」入口：未选输入/输出文件夹时依次引导选择，否则直接开始本地粗剪。</summary>
    private void EnterLocalCut()
    {
        if (string.IsNullOrWhiteSpace(InputDirectory)) { BrowseInput(); return; }
        if (string.IsNullOrWhiteSpace(OutputDirectory)) { BrowseOutput(); return; }
        if (IsBusy) return;
        if (StartCommand.CanExecute(null)) StartCommand.Execute(null);
    }

    private void BrowseInput()
    {
        var picked = _dialogs.PickFolder("选择输入文件夹（放原视频）", InputDirectory);
        if (picked is null) return;
        InputDirectory = picked;
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            // 默认建议：输入目录旁边的“QuickCut导出”
            try
            {
                var parent = System.IO.Path.GetDirectoryName(picked.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parent)) OutputDirectory = System.IO.Path.Combine(parent, "QuickCut导出");
            }
            catch { /* 忽略 */ }
        }
    }

    private void BrowseOutput()
    {
        var picked = _dialogs.PickFolder("选择输出文件夹（统一存放导出片段）", OutputDirectory);
        if (picked is null) return;
        OutputDirectory = picked;
    }

    public async Task RefreshAsync()
    {
        var project = await _repo.GetProjectAsync();
        var videos = await _repo.GetVideosAsync();
        var clips = await _repo.GetAllClipsAsync();
        var settings = _owner.Settings;

        InputDirectory = !string.IsNullOrWhiteSpace(project.InputDirectory) ? project.InputDirectory : settings.DefaultInputDirectory;
        OutputDirectory = !string.IsNullOrWhiteSpace(project.OutputDirectory) ? project.OutputDirectory : settings.DefaultOutputDirectory;
        _recursive = settings.RecursiveScan;
        OnPropertyChanged(nameof(Recursive));

        TotalCount = videos.Count;
        InProgressCount = videos.Count(v => v.Status == VideoStatus.InProgress);
        ProcessedCount = videos.Count(v => v.Status is VideoStatus.Completed or VideoStatus.CompletedWithErrors);
        PendingCount = TotalCount - ProcessedCount;
        ClipCount = clips.Count;
        ExportedClipCount = clips.Count(c => c.ExportStatus == ClipExportStatus.Exported);
        ProgressPercent = TotalCount > 0 ? Math.Round(ProcessedCount * 100.0 / TotalCount) : 0;

        var current = videos.FirstOrDefault(v => v.Id == project.CurrentVideoId);
        if (TotalCount == 0)
        {
            LastProgressText = "还没有项目：选好输入/输出文件夹后点击「开始粗剪」";
        }
        else if (current is not null)
        {
            LastProgressText = $"上次停在 第 {current.SortIndex + 1} 个 · {current.FileName}（已处理 {ProcessedCount} / {TotalCount}）";
        }
        else
        {
            LastProgressText = $"已处理 {ProcessedCount} / {TotalCount} · {ClipSummaryText}";
        }
        OnPropertyChanged(nameof(StartButtonText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
}
