using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public enum HomeScope { All, Local }

/// <summary>
/// 首页：统一纵向任务列表（「我的处理任务」）。把本地文件夹任务、旧版本地项目与在线任务统一展示为任务卡片，
/// 支持统计筛选（全部 / 处理中 / 待继续 / 已完成）与排序（最近使用 / 创建时间 / 处理中优先 / 已完成优先）。
/// </summary>
public sealed class HomeViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly IDialogService _dialogs;
    private readonly IQuickCutRepository _repo;
    private readonly TaskBoardService _board;
    private readonly IThumbnailService _thumbnails;
    private readonly ConcurrentDictionary<string, byte> _coverLoading = new(StringComparer.OrdinalIgnoreCase);

    private HomeScope _scope = HomeScope.All;
    private string _filter = "all";
    private int _selectedSortIndex;
    private bool _isBusy;
    private bool _isNewTaskMenuOpen;
    private string _errorMessage = "";
    private string _recoveryNotice = "";
    private List<TaskBoardItem> _items = new();

    // 旧版本地项目字段（保留给旧流程与自动化测试使用；新首页不直接展示这些输入框）
    private string _inputDirectory = "";
    private string _outputDirectory = "";
    private bool _recursive;

    private string _ffmpegText = "正在检测 FFmpeg…";
    private bool _ffmpegOk;

    public HomeViewModel(MainViewModel owner, IDialogService dialogs, IQuickCutRepository repo, TaskBoardService board, IThumbnailService thumbnails)
    {
        _owner = owner;
        _dialogs = dialogs;
        _repo = repo;
        _board = board;
        _thumbnails = thumbnails;

        BrowseInputCommand = new RelayCommand(BrowseInput);
        BrowseOutputCommand = new RelayCommand(BrowseOutput);
        StartCommand = new AsyncRelayCommand(() => _owner.StartCutAsync(), () => !IsBusy, ex => SetError("无法开始：" + ex.Message));
        OpenSettingsCommand = new AsyncRelayCommand(() => _owner.OpenSettingsDrawerAsync(), onError: ex => SetError("打开设置失败：" + ex.Message));
        OnlineEntryCommand = new AsyncRelayCommand(() => _owner.NavigateOnlineAsync(), () => !IsBusy, ex => SetError("无法打开在线视频：" + ex.Message));
        LocalEntryCommand = new AsyncRelayCommand(() => _owner.NewLocalTaskAsync(), () => !IsBusy, ex => SetError("无法新建本地任务：" + ex.Message));
        NewLocalTaskCommand = new AsyncRelayCommand(() => _owner.NewLocalTaskAsync(), () => !IsBusy, ex => SetError("无法新建本地任务：" + ex.Message));
        NewTaskCommand = new RelayCommand(() => IsNewTaskMenuOpen = true);
        NewLocalTaskWizardCommand = new AsyncRelayCommand(() => StartNewTaskWizard("local"), () => !IsBusy, ex => SetError("无法新建本地任务：" + ex.Message));
        NewOnlineTaskWizardCommand = new AsyncRelayCommand(() => StartNewTaskWizard("online"), () => !IsBusy, ex => SetError("无法新建在线任务：" + ex.Message));
        OpenTagManagerCommand = new AsyncRelayCommand(() => _owner.OpenTagManagerDrawerAsync(), onError: ex => SetError("打开标签管理失败：" + ex.Message));
        RefreshFfmpegCommand = new AsyncRelayCommand(() => _owner.RedetectFfmpegAsync(), onError: ex => _owner.Home.SetFfmpegStatus("检测失败：" + ex.Message, false));
        RefreshCommand = new AsyncRelayCommand(() => _owner.RefreshHomeAsync(), onError: ex => SetError("刷新任务列表失败：" + ex.Message));
        ContinueTaskCommand = new AsyncRelayCommand<TaskCardViewModel>(c => c is null ? Task.CompletedTask : _owner.ContinueTaskAsync(c), c => c is not null && !IsBusy, ex => SetError("无法继续任务：" + ex.Message));
        AbandonTaskCommand = new AsyncRelayCommand<TaskCardViewModel>(c => c is null ? Task.CompletedTask : _owner.AbandonTaskAsync(c), c => c is not null && !IsBusy, ex => SetError("放弃任务失败：" + ex.Message));
        DeleteTaskCommand = new AsyncRelayCommand<TaskCardViewModel>(c => c is null ? Task.CompletedTask : _owner.DeleteTaskAsync(c), c => c is not null && !IsBusy, ex => SetError("删除任务失败：" + ex.Message));
        SetFilterCommand = new RelayCommand<string>(SetFilter);
    }

    // ===== 视图状态 =====

    public ObservableCollection<TaskCardViewModel> Tasks { get; } = new();

    public HomeScope Scope
    {
        get => _scope;
        private set
        {
            if (!SetProperty(ref _scope, value)) return;
            OnPropertyChanged(nameof(IsAllScope));
            OnPropertyChanged(nameof(IsLocalScope));
            OnPropertyChanged(nameof(ScopeTitle));
            OnPropertyChanged(nameof(ScopeSubtitle));
        }
    }
    public bool IsAllScope => _scope == HomeScope.All;
    public bool IsLocalScope => _scope == HomeScope.Local;
    public string ScopeTitle => "我的处理任务";
    public string ScopeSubtitle => "本地与在线任务统一在这里排队，随时继续处理";

    public string ActiveFilter => _filter;
    public bool IsFilterAll => _filter == "all";
    public bool IsFilterActive => _filter == "active";
    public bool IsFilterContinue => _filter == "continue";
    public bool IsFilterCompleted => _filter == "completed";

    public IReadOnlyList<string> SortOptions { get; } = new[] { "最近使用", "创建时间", "处理中优先", "已完成优先" };
    public int SelectedSortIndex
    {
        get => _selectedSortIndex;
        set
        {
            int clamped = Math.Clamp(value, 0, SortOptions.Count - 1);
            if (!SetProperty(ref _selectedSortIndex, clamped)) return;
            ApplyView();
        }
    }

    // ===== 统计 =====

    public int TotalCount { get; private set; }
    public int InProgressCount { get; private set; }
    public int ContinueCount { get; private set; }
    public int CompletedCount { get; private set; }
    public int ShownCount { get; private set; }

    // ===== 旧版单一本地项目统计（保留给旧流程与自动化测试；新首页卡片使用上面的任务统计）=====
    private int _pendingCount;
    private int _processedCount;
    private int _legacyClipCount;
    private int _legacyExportedCount;
    private int _legacyTotal;
    private string _lastProgressText = "";
    private double _legacyProgressPercent;
    public int PendingCount { get => _pendingCount; private set => SetProperty(ref _pendingCount, value); }
    public int ProcessedCount { get => _processedCount; private set => SetProperty(ref _processedCount, value); }
    public int ClipCount { get => _legacyClipCount; private set => SetProperty(ref _legacyClipCount, value); }
    public int ExportedClipCount { get => _legacyExportedCount; private set => SetProperty(ref _legacyExportedCount, value); }
    public bool HasProject => _legacyTotal > 0;
    public string InProgressText => InProgressCount > 0 ? $"其中 {InProgressCount} 个任务进行中" : "没有进行中的任务";
    public string ClipSummaryText => _legacyClipCount == 0 ? "还没有确认任何片段" : $"共 {_legacyClipCount} 个片段 · 已导出 {_legacyExportedCount} 个";
    public string LastProgressText { get => _lastProgressText; private set => SetProperty(ref _lastProgressText, value); }
    public double ProgressPercent { get => _legacyProgressPercent; private set => SetProperty(ref _legacyProgressPercent, value); }
    public string StartButtonText => IsBusy ? "正在准备…" : (ProcessedCount > 0 && ProcessedCount < _legacyTotal ? "继续粗剪" : "开始粗剪");
    public string StartHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(InputDirectory)) return "先选择放原视频的输入文件夹";
            if (string.IsNullOrWhiteSpace(OutputDirectory)) return "再选择统一存放导出片段的输出文件夹";
            return Recursive ? "将扫描输入文件夹及其所有子文件夹" : "只扫描输入文件夹第一层（不递归）";
        }
    }
    public bool IsEmpty => Tasks.Count == 0;
    public bool HasTasks => Tasks.Count > 0;
    public string EmptyText => "点击右上角「新建任务」创建本地或在线视频任务。";

    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            CommandManager.InvalidateRequerySuggested();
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

    public string FfmpegText { get => _ffmpegText; private set => SetProperty(ref _ffmpegText, value); }
    public bool FfmpegOk { get => _ffmpegOk; private set => SetProperty(ref _ffmpegOk, value); }

    // ===== 旧版字段（保留给 StartCutAsync 与自动化测试）=====
    public string InputDirectory
    {
        get => _inputDirectory;
        set { if (SetProperty(ref _inputDirectory, value ?? "")) ClearError(); }
    }
    public string OutputDirectory
    {
        get => _outputDirectory;
        set { if (SetProperty(ref _outputDirectory, value ?? "")) ClearError(); }
    }
    public bool Recursive
    {
        get => _recursive;
        set { if (SetProperty(ref _recursive, value)) ClearError(); }
    }

    public bool IsNewTaskMenuOpen
    {
        get => _isNewTaskMenuOpen;
        set => SetProperty(ref _isNewTaskMenuOpen, value);
    }

    private async Task StartNewTaskWizard(string source)
    {
        IsNewTaskMenuOpen = false;
        await _owner.NewTaskAsync(source);
    }

    public RelayCommand BrowseInputCommand { get; }
    public RelayCommand BrowseOutputCommand { get; }
    public AsyncRelayCommand StartCommand { get; }
    public AsyncRelayCommand OpenSettingsCommand { get; }
    public AsyncRelayCommand OnlineEntryCommand { get; }
    public AsyncRelayCommand LocalEntryCommand { get; }
    public AsyncRelayCommand NewLocalTaskCommand { get; }
    public RelayCommand NewTaskCommand { get; }
    public AsyncRelayCommand NewLocalTaskWizardCommand { get; }
    public AsyncRelayCommand NewOnlineTaskWizardCommand { get; }
    public AsyncRelayCommand OpenTagManagerCommand { get; }
    public AsyncRelayCommand RefreshFfmpegCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand<TaskCardViewModel> ContinueTaskCommand { get; }
    public AsyncRelayCommand<TaskCardViewModel> AbandonTaskCommand { get; }
    public AsyncRelayCommand<TaskCardViewModel> DeleteTaskCommand { get; }
    public RelayCommand<string> SetFilterCommand { get; }

    public void SetFfmpegStatus(string text, bool ok)
    {
        FfmpegOk = ok;
        FfmpegText = text;
    }

    public void SetError(string message) => ErrorMessage = message;
    public void ClearError() => ErrorMessage = "";

    public void SetScope(HomeScope scope)
    {
        Scope = scope;
        ApplyView();
    }

    private void SetFilter(string? filter)
    {
        var f = (filter ?? "all").Trim().ToLowerInvariant();
        if (f is not ("all" or "active" or "continue" or "completed")) f = "all";
        if (_filter == f) return;
        _filter = f;
        OnPropertyChanged(nameof(ActiveFilter));
        OnPropertyChanged(nameof(IsFilterAll));
        OnPropertyChanged(nameof(IsFilterActive));
        OnPropertyChanged(nameof(IsFilterContinue));
        OnPropertyChanged(nameof(IsFilterCompleted));
        ApplyView();
    }

    private void BrowseInput()
    {
        var picked = _dialogs.PickFolder("选择输入文件夹（放原视频）", InputDirectory);
        if (picked is null) return;
        InputDirectory = picked;
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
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

    /// <summary>刷新任务列表：从数据库重新投影，保留当前筛选与排序。</summary>
    public async Task RefreshAsync()
    {
        var project = await _repo.GetProjectAsync();
        var settings = _owner.Settings;
        InputDirectory = !string.IsNullOrWhiteSpace(project.InputDirectory) ? project.InputDirectory : settings.DefaultInputDirectory;
        OutputDirectory = !string.IsNullOrWhiteSpace(project.OutputDirectory) ? project.OutputDirectory : settings.DefaultOutputDirectory;
        _recursive = settings.RecursiveScan;
        OnPropertyChanged(nameof(Recursive));

        // 旧版单一本地项目统计（task_id 为空的本地视频）
        var legacyVideos = await _repo.GetVideosAsync();
        var legacyIds = legacyVideos.Select(v => v.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacyClips = (await _repo.GetAllClipsAsync()).Where(c => legacyIds.Contains(c.VideoId)).ToList();
        _legacyTotal = legacyVideos.Count;
        PendingCount = legacyVideos.Count(v => v.Status is VideoStatus.Pending or VideoStatus.InProgress);
        ProcessedCount = legacyVideos.Count(v => v.Status is VideoStatus.Completed or VideoStatus.CompletedWithErrors);
        ClipCount = legacyClips.Count;
        ExportedClipCount = legacyClips.Count(c => c.ExportStatus == ClipExportStatus.Exported);
        ProgressPercent = _legacyTotal > 0 ? Math.Round(ProcessedCount * 100.0 / _legacyTotal) : 0;
        var current = legacyVideos.FirstOrDefault(v => v.Id == project.CurrentVideoId);
        LastProgressText = _legacyTotal == 0
            ? "还没有旧版本地项目"
            : (current is not null
                ? $"上次停在 第 {current.SortIndex + 1} 个 · {current.FileName}（已处理 {ProcessedCount} / {_legacyTotal}）"
                : $"已处理 {ProcessedCount} / {_legacyTotal} · {ClipSummaryText}");
        OnPropertyChanged(nameof(HasProject));
        OnPropertyChanged(nameof(StartButtonText));
        OnPropertyChanged(nameof(StartHint));
        OnPropertyChanged(nameof(InProgressText));

        _items = (await _board.GetBoardAsync()).ToList();
        RecomputeStats();
        ApplyView();
        CommandManager.InvalidateRequerySuggested();
    }

    private void RecomputeStats()
    {
        var scoped = Scoped();
        TotalCount = scoped.Count;
        InProgressCount = scoped.Count(i => i.Status.IsActive());
        CompletedCount = scoped.Count(i => i.Status == ProjectTaskStatus.Completed);
        ContinueCount = scoped.Count(i => i.Status.IsPendingContinue());
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(InProgressCount));
        OnPropertyChanged(nameof(ContinueCount));
        OnPropertyChanged(nameof(CompletedCount));
    }

    private List<TaskBoardItem> Scoped()
    {
        return _scope == HomeScope.Local
            ? _items.Where(i => !i.IsOnline && i.Status != ProjectTaskStatus.Abandoned).ToList()
            : _items.Where(i => i.Status != ProjectTaskStatus.Abandoned).ToList();
    }

    private void ApplyView()
    {
        IEnumerable<TaskBoardItem> query = Scoped();
        query = _filter switch
        {
            "active" => query.Where(i => i.Status.IsActive()),
            "continue" => query.Where(i => i.Status.IsPendingContinue()),
            "completed" => query.Where(i => i.Status == ProjectTaskStatus.Completed),
            _ => query
        };

        query = _selectedSortIndex switch
        {
            1 => query.OrderByDescending(i => i.CreatedAt),
            2 => query.OrderByDescending(i => i.Status.IsActive()).ThenByDescending(i => i.LastAccessedAt),
            3 => query.OrderByDescending(i => i.Status == ProjectTaskStatus.Completed).ThenByDescending(i => i.LastAccessedAt),
            _ => query.OrderByDescending(i => i.LastAccessedAt)
        };

        var list = query.Select(i => new TaskCardViewModel(i)).ToList();
        Tasks.Clear();
        foreach (var card in list) Tasks.Add(card);
        ShownCount = list.Count;
        OnPropertyChanged(nameof(ShownCount));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasTasks));
        OnPropertyChanged(nameof(EmptyText));

        // 本地任务没有现成封面：后台从当前视频抽一帧作为预览图（按任务 ID 缓存，只抽一次）
        foreach (var card in list) EnsureCover(card);
    }

    private void EnsureCover(TaskCardViewModel card)
    {
        var item = card.Item;
        if (card.HasCover || string.IsNullOrWhiteSpace(item.CoverSourcePath) || string.IsNullOrWhiteSpace(item.CoverKey)) return;
        string key = item.CoverKey!;
        if (!_coverLoading.TryAdd(key, 0)) return;
        string source = item.CoverSourcePath!;
        long timeMs = item.CoverTimeMs;
        _ = Task.Run(async () =>
        {
            try
            {
                var path = await _thumbnails.GenerateThumbnailAsync(source, timeMs, key).ConfigureAwait(false);
                if (string.IsNullOrEmpty(path)) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is null) return;
                await dispatcher.InvokeAsync(() =>
                {
                    var target = Tasks.FirstOrDefault(c => string.Equals(c.Item.CoverKey, key, StringComparison.OrdinalIgnoreCase));
                    target?.SetCover(path);
                });
            }
            catch
            {
                // 封面生成失败不影响任务列表（卡片继续显示类型图标）
            }
            finally
            {
                _coverLoading.TryRemove(key, out _);
            }
        });
    }
}
