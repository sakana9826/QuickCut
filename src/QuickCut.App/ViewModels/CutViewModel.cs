using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.App.ViewModels;

public enum StatusTone { Info, Success, Warning, Error }

/// <summary>粗剪工作台：播放控制、I/O 标记、片段确认与列表、批量流复制导出、自动切换下一个视频。</summary>
public sealed class CutViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly IQuickCutRepository _repo;
    private readonly IMediaAnalyzer _analyzer;
    private readonly IClipExportService _exporter;
    private readonly IFullVideoExportService _fullExporter;
    private readonly IVlcPlaybackService _playback;
    private readonly IThumbnailService _thumbnails;
    private readonly ISettingsService _settingsService;
    private readonly IDialogService _dialogs;
    private readonly LocalTaskService _localTasks;
    private readonly IWaveformService _waveform;
    private readonly Dispatcher _dispatcher;

    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _autoAdvanceTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly SemaphoreSlim _openLock = new(1, 1);
    private int _openGeneration;

    private AppSettings _settings = new();
    private ProjectState _project = new();
    private List<VideoItem> _videos = new();
    private List<ClipItem> _clips = new();
    private VideoRowViewModel? _currentRow;
    private VideoItem? _current;
    private MediaAnalysis? _analysis;
    private long[] _frames = Array.Empty<long>();
    private long[] _keyframes = Array.Empty<long>();
    private string? _loadError;
    private bool _active;
    private bool _suppressRowSelection;
    private CancellationTokenSource? _exportCts;
    private int _autosaveAccum;
    private bool _isScrubbing;
    private bool _wasPlayingBeforeScrub;
    private long _lastScrubSeekTick;
    private long _pendingScrubMs = -1;

    // ===== 构造 =====
    public CutViewModel(
        MainViewModel owner,
        IQuickCutRepository repo,
        IMediaAnalyzer analyzer,
        IClipExportService exporter,
        IFullVideoExportService fullExporter,
        IVlcPlaybackService playback,
        IThumbnailService thumbnails,
        ISettingsService settingsService,
        IDialogService dialogs,
        LocalTaskService localTasks,
        IWaveformService waveform)
    {
        _owner = owner;
        _repo = repo;
        _analyzer = analyzer;
        _exporter = exporter;
        _fullExporter = fullExporter;
        _playback = playback;
        _thumbnails = thumbnails;
        _settingsService = settingsService;
        _dialogs = dialogs;
        _localTasks = localTasks;
        _waveform = waveform;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(80) };
        _pollTimer.Tick += (_, _) => OnPollTick();

        _autoAdvanceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1700) };
        _autoAdvanceTimer.Tick += async (_, _) =>
        {
            _autoAdvanceTimer.Stop();
            try { await AdvanceToNextAsync(); }
            catch (Exception ex) { Log.Error(ex, "自动切换到下一个视频失败"); SetStatus("切换到下一个视频失败：" + ex.Message, StatusTone.Error); }
        };

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.2) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ShowToast = false; };

        _playback.StateChanged += (_, _) => _dispatcher.BeginInvoke(new Action(() => { if (_active) OnPlaybackStateChanged(); }));
        _playback.TimeChanged += (_, ms) => _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_active || _isScrubbing) return;
            if (!_playback.IsPlaying) SetCurrentTime(ms);
        }));
        _playback.MediaEnded += (_, _) => _dispatcher.BeginInvoke(new Action(OnMediaEnded));
        _playback.PlaybackError += (_, msg) => _dispatcher.BeginInvoke(new Action(() => SetStatus(msg, StatusTone.Error)));

        BackCommand = new RelayCommand(() => _owner.NavigateHome());
        OpenSettingsCommand = new AsyncRelayCommand(() => _owner.OpenSettingsDrawerAsync(), onError: ex => SetStatus("打开设置失败：" + ex.Message, StatusTone.Error));
        OpenTagManagerCommand = new AsyncRelayCommand(OpenTagManagerAsync, onError: ex => SetStatus("打开标签管理失败：" + ex.Message, StatusTone.Error));
        PlayPauseCommand = new AsyncRelayCommand(TogglePlayAsync, () => CanControl, onError: OnCommandError);
        StepBackCommand = new AsyncRelayCommand(() => StepAsync(-1), () => CanControl, OnCommandError);
        StepForwardCommand = new AsyncRelayCommand(() => StepAsync(1), () => CanControl, OnCommandError);
        JumpBackCommand = new RelayCommand(() => JumpBy(-1000), () => CanControl);
        JumpForwardCommand = new RelayCommand(() => JumpBy(1000), () => CanControl);
        SetInCommand = new RelayCommand(SetIn, () => CanControl);
        SetOutCommand = new RelayCommand(SetOut, () => CanControl);
        CancelMarkCommand = new RelayCommand(CancelMark);
        ClearInCommand = new RelayCommand(ClearIn, () => HasInPoint || HasOutPoint);
        ClearOutCommand = new RelayCommand(ClearOut, () => HasOutPoint);
        ConfirmClipCommand = new AsyncRelayCommand(ConfirmClipAsync, () => CanControl && !IsExporting && !ShowExportResult, OnCommandError);
        DeleteClipCommand = new AsyncRelayCommand<ClipCardViewModel>(DeleteClipAsync, c => c is not null && !IsExporting, OnCommandError);
        RetryClipCommand = new AsyncRelayCommand<ClipCardViewModel>(RetryClipAsync, c => c is not null && !IsExporting, OnCommandError);
        SelectClipCommand = new RelayCommand<ClipCardViewModel>(SelectClip, c => c is not null);
        EditClipCommand = new AsyncRelayCommand<ClipCardViewModel>(EditClipAsync, c => c is not null && !IsExporting && CanControl, OnCommandError);
        KeepOriginalCommand = new AsyncRelayCommand(CompleteKeepOriginalAsync, () => !IsExporting && !IsLoadingVideo, OnCommandError);
        DropOriginalCommand = new AsyncRelayCommand(CompleteDropOriginalAsync, () => !IsExporting && !IsLoadingVideo, OnCommandError);
        CancelExportCommand = new RelayCommand(CancelExport, () => IsExporting && CanCancelExport);
        RetryAllFailedCommand = new AsyncRelayCommand(RetryRemainingAsync, () => !IsExporting, OnCommandError);
        RetryFailedItemCommand = new AsyncRelayCommand<ExportFailureViewModel>(RetryFailedItemAsync, f => f is not null && !IsExporting, OnCommandError);
        CloseExportResultCommand = new RelayCommand(() => ShowExportResult = false);
        ExportResultNextCommand = new AsyncRelayCommand(GoNextFromResultAsync, () => !IsExporting, OnCommandError);
        AbandonVideoCommand = new AsyncRelayCommand(AbandonVideoAsync, () => _current is not null && !IsLoadingVideo, OnCommandError);
    }

    /// <summary>当前粗剪会话所属的本地文件夹任务 ID（旧版单一本地项目 / 在线会话为 null）。</summary>
    public string? CurrentTaskId { get; set; }

    private async Task UpdateTaskStateAsync(ProjectTaskStatus? status, string? currentItemId = null)
    {
        if (string.IsNullOrWhiteSpace(CurrentTaskId)) return;
        try
        {
            var task = await _repo.GetTaskAsync(CurrentTaskId!);
            if (task is null) return;
            if (currentItemId is not null) task.CurrentItemId = currentItemId;
            if (status.HasValue)
            {
                // 已完成 / 导出失败 / 已放弃的任务不被「暂停」覆盖
                bool protectedStatus = task.Status is ProjectTaskStatus.Completed or ProjectTaskStatus.ExportFailed or ProjectTaskStatus.Abandoned;
                if (!(protectedStatus && status.Value == ProjectTaskStatus.Paused))
                    task.Status = status.Value;
            }
            task.LastAccessedAt = DateTimeOffset.Now;
            task.UpdatedAt = DateTimeOffset.Now;
            await _repo.UpsertTaskAsync(task);
        }
        catch (Exception ex) { Log.Warning(ex, "更新本地任务状态失败"); }
    }

    private async Task RefreshTaskStatsAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentTaskId)) return;
        try
        {
            var task = await _localTasks.RefreshStatsAsync(CurrentTaskId!);
            if (task.Status is ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting or ProjectTaskStatus.WaitingExport)
                await UpdateTaskStateAsync(ProjectTaskStatus.Paused);
        }
        catch (Exception ex) { Log.Warning(ex, "刷新任务进度失败"); }
    }

    private void OnCommandError(Exception ex)
    {
        Log.Error(ex, "粗剪操作失败");
        SetStatus("操作失败：" + ex.Message, StatusTone.Error);
    }

    // ===== 页面事件 =====
    public event Action? SubtitleChanged;

    /// <summary>供 View 绑定到 LibVLCSharp 的 VideoView。</summary>
    public LibVLCSharp.Shared.MediaPlayer Player => _playback.Player;

    /// <summary>快捷键只在粗剪工作状态下生效：导出中 / 结果面板打开 / 没有视频时一律不响应。</summary>
    public bool ShortcutsEnabled => _active && !IsExporting && !ShowExportResult && _current is not null && !IsLoadingVideo;

    public void HandlePlayPause() { if (CanControl) _ = TogglePlayAsync(); }
    public void HandleStep(int direction) { if (CanControl) _ = StepAsync(direction); }
    public void HandleConfirmClip() { if (ShortcutsEnabled) ConfirmClipCommand.Execute(null); }

    // ===== 绑定集合 =====
    public ObservableCollection<VideoRowViewModel> Videos { get; } = new();
    public ObservableCollection<ClipCardViewModel> Clips { get; } = new();
    public ObservableCollection<ExportFailureViewModel> ExportFailures { get; } = new();
    public IReadOnlyList<string> SpeedLabels { get; } = new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "2×" };

    // ===== 当前视频 =====
    private bool _isLoadingVideo;
    public bool IsLoadingVideo
    {
        get => _isLoadingVideo;
        private set { if (SetProperty(ref _isLoadingVideo, value)) { OnPropertyChanged(nameof(CanControl)); OnPropertyChanged(nameof(LoadingText)); } }
    }
    public string LoadingText => IsLoadingVideo ? "正在分析视频…" : "";

    public VideoItem? CurrentVideo
    {
        get => _current;
        private set
        {
            if (!SetProperty(ref _current, value)) return;
            RaiseCurrentVideoProps();
        }
    }

    public bool HasCurrentVideo => _current is not null;
    public IReadOnlyList<long> KeyframesMs => _keyframes;
    public event Action? KeyframesChanged;
    private void RaiseKeyframesChanged()
    {
        OnPropertyChanged(nameof(KeyframesMs));
        KeyframesChanged?.Invoke();
    }
    public bool CanControl => _current is not null && _loadError is null && !IsLoadingVideo;
    public string VideoTitle => _current?.FileName ?? "未选择视频";
    public string VideoIndexText
    {
        get
        {
            if (_currentRow is null) return "";
            return $"第 {_currentRow.IndexZeroBased + 1} / {Videos.Count} 个";
        }
    }
    public bool IsVfr => _current?.IsVfr ?? false;
    /// <summary>当前素材是否为纯音频（在线「仅音频模式」下载的音频 / 无视频流的音频文件）：显示音频播放器与波形，不显示视频画面。</summary>
    public bool IsAudioMode => _current?.IsAudioOnly ?? false;
    public bool IsVideoMode => !IsAudioMode;
    private ImageSource? _waveformImage;
    public ImageSource? WaveformImage { get => _waveformImage; private set { if (SetProperty(ref _waveformImage, value)) OnPropertyChanged(nameof(HasWaveform)); } }
    public bool HasWaveform => _waveformImage is not null;
    public string AudioModeBadge => IsAudioMode ? "仅音频" : "";
    public string AudioMetaText
    {
        get
        {
            var c = _current;
            if (c is null) return "";
            if (!c.IsAudioOnly) return "";
            var parts = new List<string> { "音频" };
            if (!string.IsNullOrWhiteSpace(c.AudioCodec)) parts.Add(c.AudioCodec!.ToUpperInvariant());
            if (c.DurationMs > 0) parts.Add(TimeFormatter.Format(c.DurationMs));
            if (!string.IsNullOrWhiteSpace(c.Extension)) parts.Add(c.Extension.TrimStart('.').ToUpperInvariant());
            if (c.FileSizeBytes > 0) parts.Add(c.FileSizeBytes >= 1048576 ? $"{c.FileSizeBytes / 1048576.0:0.0} MB" : $"{c.FileSizeBytes / 1024.0:0} KB");
            return string.Join(" · ", parts);
        }
    }
    public string AudioHintText => IsAudioMode
        ? "音频片段使用音频流复制导出（不重编码），点击波形可定位。"
        : "导出使用 Stream Copy：保持原编码与画质，不重新编码；起止点向外对齐关键帧。";
    public string PreviewHintText => IsAudioMode
        ? "点击波形定位 · ← → 后退/前进 0.2 秒"
        : "点击定位 · 拖动播放头或 I / O 握柄 · 滚轮 ±1 秒";
    public string VideoMetaText
    {
        get
        {
            if (_current is null) return "";
            if (!_current.IsAnalyzed) return _current.DurationMs > 0 ? TimeFormatter.Format(_current.DurationMs) : "尚未分析";
            string fps = _current.NominalFps > 0 ? $"{_current.NominalFps:0.###}" : $"{_current.AvgFps:0.###}";
            string vcodec = PrettyCodec(_current.VideoCodec);
            string acodec = string.IsNullOrWhiteSpace(_current.AudioCodec) ? "无音轨" : PrettyCodec(_current.AudioCodec);
            string vfr = _current.IsVfr ? $" · 平均 {_current.AvgFps:0.##} fps（变帧率）" : "";
            return $"{_current.Width}×{_current.Height} · {fps} fps{vfr} · {vcodec} / {acodec} · {TimeFormatter.Format(_current.DurationMs)}";
        }
    }
    public string VideoStatusText => _current?.StatusDisplayText ?? "";
    public Brush VideoStatusBrush => BrushHelper.ForVideoStatus(_current?.ResultKind == VideoResultKind.None ? (_current?.Status ?? VideoStatus.Pending) : VideoStatus.Completed);
    public string VideoErrorText => _loadError ?? _current?.ErrorMessage ?? "";
    public bool HasVideoError => !string.IsNullOrEmpty(_loadError);

    private static string PrettyCodec(string? codec)
    {
        if (string.IsNullOrWhiteSpace(codec)) return "未知";
        return codec.Trim().ToLowerInvariant() switch
        {
            "h264" => "H.264",
            "hevc" or "h265" => "H.265/HEVC",
            "vp8" => "VP8",
            "vp9" => "VP9",
            "av1" => "AV1",
            "mpeg4" => "MPEG-4",
            "mjpeg" => "MJPEG",
            "aac" => "AAC",
            "mp3" => "MP3",
            "opus" => "Opus",
            "vorbis" => "Vorbis",
            "flac" => "FLAC",
            "ac3" => "AC-3",
            "eac3" => "E-AC-3",
            "pcm_s16le" or "pcm_s24le" or "pcm_f32le" => "PCM",
            _ => codec.Trim().ToUpperInvariant()
        };
    }

    private void RaiseCurrentVideoProps()
    {
        OnPropertyChanged(nameof(HasCurrentVideo));
        OnPropertyChanged(nameof(CanControl));
        OnPropertyChanged(nameof(VideoTitle));
        OnPropertyChanged(nameof(VideoIndexText));
        OnPropertyChanged(nameof(IsVfr));
        OnPropertyChanged(nameof(VideoMetaText));
        OnPropertyChanged(nameof(VideoStatusText));
        OnPropertyChanged(nameof(VideoStatusBrush));
        OnPropertyChanged(nameof(VideoErrorText));
        OnPropertyChanged(nameof(HasVideoError));
        OnPropertyChanged(nameof(HasNoClips));
        OnPropertyChanged(nameof(ClipsHeaderText));
        OnPropertyChanged(nameof(ClipStatusLine));
        SubtitleChanged?.Invoke();
        OnPropertyChanged(nameof(IsAudioMode));
        OnPropertyChanged(nameof(IsVideoMode));
        OnPropertyChanged(nameof(AudioModeBadge));
        OnPropertyChanged(nameof(AudioHintText));
        OnPropertyChanged(nameof(PreviewHintText));
        OnPropertyChanged(nameof(AudioMetaText));
    }

    private VideoRowViewModel? _selectedVideoRow;
    public VideoRowViewModel? SelectedVideoRow
    {
        get => _selectedVideoRow;
        set
        {
            if (!SetProperty(ref _selectedVideoRow, value)) return;
            if (_suppressRowSelection || value is null) return;
            if (ReferenceEquals(value, _currentRow)) return;
            if (IsExporting)
            {
                SetStatus("正在导出，暂时不能切换视频。", StatusTone.Warning);
                SyncSelectedRowToCurrent();
                return;
            }
            _ = SwitchVideoAsync(value);
        }
    }

    private void SyncSelectedRowToCurrent()
    {
        _suppressRowSelection = true;
        SelectedVideoRow = _currentRow;
        _suppressRowSelection = false;
    }

    private async Task SwitchVideoAsync(VideoRowViewModel row)
    {
        if (IsExporting) { SyncSelectedRowToCurrent(); return; }
        _autoAdvanceTimer.Stop();
        ShowExportResult = false;
        ShowToast = false;
        await OpenVideoAsync(row, resumePosition: true);
    }

    // ===== 播放 / 时间 =====
    private bool _isPlaying;
    public bool IsPlaying
    {
        get => _isPlaying;
        private set
        {
            if (!SetProperty(ref _isPlaying, value)) return;
            OnPropertyChanged(nameof(PlayGlyph));
            OnPropertyChanged(nameof(PlayTooltip));
        }
    }
    public string PlayGlyph => _isPlaying ? "\uE769" : "\uE768";
    public string PlayTooltip => _isPlaying ? "暂停（Space）" : "播放（Space）";

    private long _currentTimeMs;
    public long CurrentTimeMs
    {
        get => _currentTimeMs;
        private set
        {
            if (!SetProperty(ref _currentTimeMs, value)) return;
            OnPropertyChanged(nameof(CurrentTimeText));
        }
    }
    public string CurrentTimeText => TimeFormatter.Format(_currentTimeMs);

    private long _durationMs;
    public long DurationMs
    {
        get => _durationMs;
        private set
        {
            if (!SetProperty(ref _durationMs, value)) return;
            OnPropertyChanged(nameof(DurationText));
        }
    }
    public string DurationText => TimeFormatter.Format(_durationMs);

    private int _selectedSpeedIndex = 2;
    public int SelectedSpeedIndex
    {
        get => _selectedSpeedIndex;
        set
        {
            if (value < 0 || value >= PlaybackSpeeds.All.Count) return;
            if (!SetProperty(ref _selectedSpeedIndex, value)) return;
            double speed = PlaybackSpeeds.All[value];
            try { _playback.SetSpeed(speed); } catch (Exception ex) { Log.Debug(ex, "设置播放速度失败"); }
            SetStatus($"播放速度 {speed:0.##}×", StatusTone.Info);
        }
    }

    // ===== 标记 =====
    private long? _inPointMs;
    private long? _outPointMs;
    public long? InPointMs => _inPointMs;
    public long? OutPointMs => _outPointMs;
    public bool HasInPoint => _inPointMs.HasValue;
    public bool HasOutPoint => _outPointMs.HasValue;
    public string InPointText => _inPointMs.HasValue ? TimeFormatter.Format(_inPointMs.Value) : "—";
    public string OutPointText => _outPointMs.HasValue ? TimeFormatter.Format(_outPointMs.Value) : "—";
    public string RangeDurationText => _inPointMs.HasValue && _outPointMs.HasValue
        ? TimeFormatter.FormatDurationText(_outPointMs.Value - _inPointMs.Value)
        : "—";
    public bool HasCompleteRange => _inPointMs.HasValue && _outPointMs.HasValue && _outPointMs.Value > _inPointMs.Value;
    public string SelectionHint
    {
        get
        {
            bool i = _inPointMs.HasValue, o = _outPointMs.HasValue;
            if (i && o) return $"区间已就绪 · Enter 加入列表（{_outPointMs!.Value - _inPointMs!.Value} 毫秒）";
            if (i) return "已设入点 · 按 O 设出点";
            if (o) return "只有出点无效 · 请按 I 设置入点";
            return "";
        }
    }

    private void ApplyMarks(long? inMs, long? outMs)
    {
        if (inMs.HasValue && outMs.HasValue && outMs.Value <= inMs.Value) outMs = null;
        // 加载视频时先恢复标记、后拿到时长：时长未知（0）时不能把上限当成 0，否则恢复出来的入点/出点会被夹成 0
        long max = _durationMs > 0 ? _durationMs : long.MaxValue;
        if (inMs.HasValue) inMs = Math.Clamp(inMs.Value, 0, max);
        if (outMs.HasValue) outMs = Math.Clamp(outMs.Value, 0, max);
        _inPointMs = inMs;
        _outPointMs = outMs;
        RaiseMarkProps();
    }

    private void RaiseMarkProps()
    {
        OnPropertyChanged(nameof(InPointMs));
        OnPropertyChanged(nameof(OutPointMs));
        OnPropertyChanged(nameof(HasInPoint));
        OnPropertyChanged(nameof(HasOutPoint));
        OnPropertyChanged(nameof(InPointText));
        OnPropertyChanged(nameof(OutPointText));
        OnPropertyChanged(nameof(RangeDurationText));
        OnPropertyChanged(nameof(HasCompleteRange));
        OnPropertyChanged(nameof(SelectionHint));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    // ===== 状态栏 =====
    private string _statusMessage = "";
    private StatusTone _statusTone = StatusTone.Info;
    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatusMessage)); }
    }
    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);
    public StatusTone StatusTone
    {
        get => _statusTone;
        private set { if (SetProperty(ref _statusTone, value)) OnPropertyChanged(nameof(StatusBrush)); }
    }
    public Brush StatusBrush => _statusTone switch
    {
        StatusTone.Success => BrushHelper.Resource("SuccessBrush", "#4ADE80"),
        StatusTone.Warning => BrushHelper.Resource("WarningBrush", "#FBBF24"),
        StatusTone.Error => BrushHelper.Resource("DangerBrush", "#F87171"),
        _ => BrushHelper.Resource("TextSecondaryBrush", "#ADA9C2")
    };

    private void SetStatus(string message, StatusTone tone)
    {
        StatusTone = tone;
        StatusMessage = message;
    }

    // ===== 片段列表 =====
    public bool HasClips => Clips.Count > 0;
    public bool HasNoClips => Clips.Count == 0;
    public int ClipCount => Clips.Count;
    public string ClipsHeaderText => $"待导出片段（{Clips.Count}）";
    public string ClipStatusLine
    {
        get
        {
            if (Clips.Count == 0) return "还没有片段";
            int exported = Clips.Count(c => c.IsExported);
            int failed = Clips.Count(c => c.CanRetry);
            string s = $"{Clips.Count} 个片段 · 已导出 {exported}";
            if (failed > 0) s += $" · 未成功 {failed}";
            else s += $" · 未导出 {Clips.Count - exported}";
            return s;
        }
    }
    private void RaiseClipProps()
    {
        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(HasNoClips));
        OnPropertyChanged(nameof(ClipCount));
        OnPropertyChanged(nameof(ClipsHeaderText));
        OnPropertyChanged(nameof(ClipStatusLine));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
    private void RebuildClipCards()
    {
        Clips.Clear();
        foreach (var clip in _clips.OrderBy(c => c.Number))
            Clips.Add(new ClipCardViewModel(clip));
        RaiseClipProps();
    }
    private async Task ReloadClipsAsync()
    {
        if (_current is null) return;
        _clips = (await _repo.GetClipsAsync(_current.Id)).OrderBy(c => c.Number).ToList();
        RebuildClipCards();
    }

    // ===== 导出状态 =====
    private bool _isExporting;
    public bool IsExporting
    {
        get => _isExporting;
        private set { if (SetProperty(ref _isExporting, value)) { OnPropertyChanged(nameof(CanCancelExport)); System.Windows.Input.CommandManager.InvalidateRequerySuggested(); } }
    }
    private bool _canCancelExport;
    public bool CanCancelExport
    {
        get => _canCancelExport;
        private set { if (SetProperty(ref _canCancelExport, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }
    private double _exportOverallPercent;
    public double ExportOverallPercent { get => _exportOverallPercent; private set => SetProperty(ref _exportOverallPercent, value); }
    private double _exportClipPercent;
    public double ExportClipPercent { get => _exportClipPercent; private set => SetProperty(ref _exportClipPercent, value); }
    private string _exportStatusText = "";
    public string ExportStatusText { get => _exportStatusText; private set => SetProperty(ref _exportStatusText, value); }
    private string _exportFileName = "";
    public string ExportFileName { get => _exportFileName; private set => SetProperty(ref _exportFileName, value); }
    private string _exportDetailText = "";
    public string ExportDetailText { get => _exportDetailText; private set => SetProperty(ref _exportDetailText, value); }
    private string _exportOverlayTitle = "正在导出片段（Stream Copy）";
    public string ExportOverlayTitle { get => _exportOverlayTitle; private set => SetProperty(ref _exportOverlayTitle, value); }

    private bool _showExportResult;
    public bool ShowExportResult
    {
        get => _showExportResult;
        private set { if (SetProperty(ref _showExportResult, value)) System.Windows.Input.CommandManager.InvalidateRequerySuggested(); }
    }
    private string _exportResultTitle = "";
    public string ExportResultTitle { get => _exportResultTitle; private set => SetProperty(ref _exportResultTitle, value); }
    private string _exportResultSummary = "";
    public string ExportResultSummary { get => _exportResultSummary; private set => SetProperty(ref _exportResultSummary, value); }
    private string _exportResultAdjustedText = "";
    public string ExportResultAdjustedText { get => _exportResultAdjustedText; private set { if (SetProperty(ref _exportResultAdjustedText, value)) OnPropertyChanged(nameof(HasAdjustedNames)); } }
    public bool HasAdjustedNames => !string.IsNullOrEmpty(_exportResultAdjustedText);
    private bool _hasExportFailures;
    public bool HasExportFailures { get => _hasExportFailures; private set => SetProperty(ref _hasExportFailures, value); }
    private int _remainingFailedCount;
    public int RemainingFailedCount { get => _remainingFailedCount; private set { if (SetProperty(ref _remainingFailedCount, value)) OnPropertyChanged(nameof(RetryAllText)); } }
    public string RetryAllText => $"重新导出未成功的片段（{RemainingFailedCount}）";
    private string _exportResultNextText = "进入下一个视频";
    public string ExportResultNextText { get => _exportResultNextText; private set => SetProperty(ref _exportResultNextText, value); }

    // ===== 轻提示 =====
    private bool _showToast;
    public bool ShowToast { get => _showToast; private set => SetProperty(ref _showToast, value); }
    private string _toastText = "";
    public string ToastText { get => _toastText; private set => SetProperty(ref _toastText, value); }
    private bool _toastIsError;
    public bool ToastIsError { get => _toastIsError; private set { if (SetProperty(ref _toastIsError, value)) OnPropertyChanged(nameof(ToastBrush)); } }
    public Brush ToastBrush => _toastIsError ? BrushHelper.Resource("DangerBrush", "#F87171") : BrushHelper.Resource("SuccessBrush", "#4ADE80");

    private void ShowToastNow(string text, bool isError)
    {
        ToastIsError = isError;
        ToastText = text;
        ShowToast = true;
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(isError ? 5.0 : 3.4);
        _toastTimer.Start();
    }

    // ===== 命令 =====
    public RelayCommand BackCommand { get; }
    public AsyncRelayCommand OpenSettingsCommand { get; }
    public AsyncRelayCommand OpenTagManagerCommand { get; }
    public AsyncRelayCommand PlayPauseCommand { get; }
    public AsyncRelayCommand StepBackCommand { get; }
    public AsyncRelayCommand StepForwardCommand { get; }
    public RelayCommand JumpBackCommand { get; }
    public RelayCommand JumpForwardCommand { get; }
    public RelayCommand SetInCommand { get; }
    public RelayCommand SetOutCommand { get; }
    public RelayCommand CancelMarkCommand { get; }
    public RelayCommand ClearInCommand { get; }
    public RelayCommand ClearOutCommand { get; }
    public AsyncRelayCommand ConfirmClipCommand { get; }
    public AsyncRelayCommand<ClipCardViewModel> DeleteClipCommand { get; }
    public AsyncRelayCommand<ClipCardViewModel> RetryClipCommand { get; }
    public RelayCommand<ClipCardViewModel> SelectClipCommand { get; }
    public AsyncRelayCommand<ClipCardViewModel> EditClipCommand { get; }
    public AsyncRelayCommand KeepOriginalCommand { get; }
    public AsyncRelayCommand DropOriginalCommand { get; }
    public RelayCommand CancelExportCommand { get; }
    public AsyncRelayCommand RetryAllFailedCommand { get; }
    public AsyncRelayCommand<ExportFailureViewModel> RetryFailedItemCommand { get; }
    public RelayCommand CloseExportResultCommand { get; }
    public AsyncRelayCommand ExportResultNextCommand { get; }
    public AsyncRelayCommand AbandonVideoCommand { get; }

    // ===== 生命周期 =====
    public async Task LoadAsync(ProjectState project, IReadOnlyList<VideoItem> videos, AppSettings settings)
    {
        _settings = settings;
        _project = project;
        _videos = videos.ToList();
        _active = true;
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        ShowToast = false;
        ShowExportResult = false;
        ExportFailures.Clear();
        HasExportFailures = false;

        int speedIndex = PlaybackSpeeds.All.ToList().FindIndex(s => Math.Abs(s - settings.DefaultPlaybackSpeed) < 0.001);
        _selectedSpeedIndex = speedIndex < 0 ? 2 : speedIndex;
        OnPropertyChanged(nameof(SelectedSpeedIndex));

        RebuildVideoRows();

        var target = _videos.FirstOrDefault(v => v.Id == project.CurrentVideoId)
                     ?? _videos.FirstOrDefault(v => v.Status == VideoStatus.InProgress)
                     ?? _videos.FirstOrDefault(v => v.Status == VideoStatus.Pending)
                     ?? _videos.FirstOrDefault();
        var row = target is null ? null : Videos.FirstOrDefault(r => r.Video.Id == target.Id);
        await OpenVideoAsync(row, resumePosition: true);
    }

    /// <summary>离开粗剪页：停止轮询与播放，并把进度落库。</summary>
    public async Task DeactivateAsync()
    {
        _active = false;
        _pollTimer.Stop();
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        ShowToast = false;
        _isScrubbing = false;
        if (IsExporting) return;
        PersistProgress();
        await UpdateTaskStateAsync(ProjectTaskStatus.Paused);
        DetachPreview();
        try { await _playback.StopAsync(); } catch (Exception ex) { Log.Debug(ex, "停止播放失败"); }
        IsPlaying = false;
    }

    // ===== 预览区（View）就绪门闩 =====
    // 粗剪页的 VideoView 只有 Loaded 之后才有真实的 HwndHost 句柄；libvlc 又只在开始播放前读取一次窗口句柄。
    // 如果先开始播放、后绑定视图，libvlc 会因为在屏幕左上角弹出独立的视频窗口，所以必须先等视图就绪再加载/播放。
    private TaskCompletionSource<bool> _viewReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void NotifyViewReady() => _viewReady.TrySetResult(true);

    /// <summary>
    /// 由粗剪视图注入：把 LibVLC 播放器与预览 VideoView 绑定（true）/ 解绑（false）。
    /// 只要播放器还挂在 VideoView 上，libvlc 的 stop 就可能与视图互锁卡死（实测：播放中停用或切视频会挂起），
    /// 所以停止前必须先解绑、重新打开前再绑定。
    /// </summary>
    public Action<bool>? SetPreviewAttached { get; set; }

    private void DetachPreview()
    {
        try { SetPreviewAttached?.Invoke(false); } catch (Exception ex) { Log.Debug(ex, "解绑预览区失败"); }
    }

    private void AttachPreview()
    {
        try { SetPreviewAttached?.Invoke(true); } catch (Exception ex) { Log.Debug(ex, "绑定预览区失败"); }
    }

    public void NotifyViewUnloaded()
    {
        if (_viewReady.Task.IsCompleted)
            _viewReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task WaitForViewReadyAsync(int timeoutMs = 4000)
    {
        var done = await Task.WhenAny(_viewReady.Task, Task.Delay(timeoutMs)).ConfigureAwait(true);
        if (!ReferenceEquals(done, _viewReady.Task))
            Log.Warning("等待粗剪页预览区就绪超时（{Ms} ms）", timeoutMs);
    }

    /// <summary>关闭窗口前调用：若正在导出则请求取消并等待当前任务安全收尾。</summary>
    public async Task ShutdownAsync()
    {
        _active = false;
        _pollTimer.Stop();
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        if (IsExporting)
        {
            try { _exportCts?.Cancel(); } catch { /* 忽略 */ }
            if (ActiveExportTaskInternal is not null)
            {
                try { await Task.WhenAny(ActiveExportTaskInternal, Task.Delay(6000)); } catch { /* 忽略 */ }
            }
        }
        await SaveProgressNowAsync();
        DetachPreview();
        try { await _playback.StopAsync(); } catch { /* 忽略 */ }
    }

    private async Task SaveProgressNowAsync()
    {
        if (_current is null) return;
        _current.PlaybackPositionMs = CurrentTimeMs;
        _current.InPointMs = _inPointMs;
        _current.OutPointMs = _outPointMs;
        _current.UpdatedAt = DateTimeOffset.Now;
        try { await _repo.UpdateVideoAsync(_current); }
        catch (Exception ex) { Log.Warning(ex, "退出前保存进度失败"); }
    }

    /// <summary>设置保存后应用（速度、自动保存等）。</summary>
    public void ApplySettings(AppSettings settings)
    {
        _settings = settings;
        int idx = PlaybackSpeeds.All.ToList().FindIndex(s => Math.Abs(s - settings.DefaultPlaybackSpeed) < 0.001);
        if (idx >= 0 && idx != _selectedSpeedIndex)
        {
            _selectedSpeedIndex = idx;
            OnPropertyChanged(nameof(SelectedSpeedIndex));
            try { _playback.SetSpeed(PlaybackSpeeds.All[idx]); } catch { /* 忽略 */ }
        }
    }

    public async Task RefreshTagsAsync()
    {
        try
        {
            _clips = _current is null
                ? new List<ClipItem>()
                : (await _repo.GetClipsAsync(_current.Id)).OrderBy(c => c.Number).ToList();
            RebuildClipCards();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "刷新标签后重载片段失败");
        }
    }

    private async Task OpenTagManagerAsync()
    {
        bool wasPlaying = _playback.IsPlaying;
        if (wasPlaying) _playback.Pause();
        await _owner.OpenTagManagerDrawerAsync();
    }

    private void RebuildVideoRows()
    {
        Videos.Clear();
        for (int i = 0; i < _videos.Count; i++)
            Videos.Add(new VideoRowViewModel(_videos[i], i));
        if (_currentRow is not null)
        {
            var match = Videos.FirstOrDefault(r => r.Video.Id == _currentRow.Video.Id);
            _currentRow = match;
            if (match is not null) match.IsCurrent = true;
        }
        SyncSelectedRowToCurrent();
    }

    // ===== 打开视频 =====
    private async Task OpenVideoAsync(VideoRowViewModel? row, bool resumePosition)
    {
        int gen = Interlocked.Increment(ref _openGeneration);
        await _openLock.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!_active) return;
            _autoAdvanceTimer.Stop();
            DetachPreview();
            await _playback.StopAsync();
            _loadError = null;
            _analysis = null;
            _frames = Array.Empty<long>();
            _keyframes = Array.Empty<long>();
            RaiseKeyframesChanged();
            _isScrubbing = false;
            _autosaveAccum = 0;
            _currentRow = row;
            foreach (var r in Videos) r.IsCurrent = ReferenceEquals(r, row);
            SyncSelectedRowToCurrent();
            ShowExportResult = false;

            _current = row?.Video;
            WaveformImage = null;
            Clips.Clear();
            _clips = new List<ClipItem>();
            ApplyMarks(null, null);
            DurationMs = 0;
            SetCurrentTime(0);
            IsPlaying = false;
            RaiseCurrentVideoProps();
            RaiseClipProps();

            if (row is null)
            {
                SetStatus("视频列表为空，请返回首页重新选择输入文件夹。", StatusTone.Warning);
                return;
            }

            var video = row.Video;
            IsLoadingVideo = true;
            _project.CurrentVideoId = video.Id;
            try { await _repo.SetCurrentVideoAsync(video.Id); } catch (Exception ex) { Log.Warning(ex, "保存当前视频失败"); }
            await UpdateTaskStateAsync(ProjectTaskStatus.Cutting, video.Id);

            if (video.Status == VideoStatus.Pending ||
                (video.Status == VideoStatus.CompletedWithErrors && video.ResultKind == VideoResultKind.None) ||
                (video.Status == VideoStatus.Completed && video.ResultKind == VideoResultKind.None))
            {
                video.Status = VideoStatus.InProgress;
                video.ResultKind = VideoResultKind.None;
                video.CompletedAt = null;
                video.UpdatedAt = DateTimeOffset.Now;
                try { await _repo.UpdateVideoAsync(video); } catch (Exception ex) { Log.Warning(ex, "更新视频状态失败"); }
                row.Refresh();
            }

            try
            {
                _clips = (await _repo.GetClipsAsync(video.Id)).OrderBy(c => c.Number).ToList();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取片段失败");
                _clips = new List<ClipItem>();
            }
            if (gen != _openGeneration) return;
            RebuildClipCards();
            ApplyMarks(video.InPointMs, video.OutPointMs);
            RaiseCurrentVideoProps();

            if (!File.Exists(video.FilePath))
            {
                _loadError = $"找不到视频文件：{video.FilePath}";
                IsLoadingVideo = false;
                SetStatus(_loadError, StatusTone.Error);
                RaiseCurrentVideoProps();
                return;
            }

            SetStatus("正在分析视频（帧率 / 关键帧 / 帧时间戳）…", StatusTone.Info);
            MediaAnalysis? analysis = null;
            try
            {
                analysis = await _analyzer.AnalyzeAsync(video.FilePath);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "分析视频失败 {File}", video.FilePath);
                _loadError = "无法读取该视频：" + ex.Message;
            }
            if (gen != _openGeneration || !_active)
            {
                IsLoadingVideo = false;
                return;
            }
            if (analysis is null)
            {
                video.ErrorMessage = _loadError;
                try { await _repo.UpdateVideoAsync(video); } catch { /* 忽略 */ }
                IsLoadingVideo = false;
                SetStatus(_loadError ?? "无法读取该视频。", StatusTone.Error);
                RaiseCurrentVideoProps();
                return;
            }

            _analysis = analysis;
            _frames = analysis.FrameTimestampsMs as long[] ?? analysis.FrameTimestampsMs.ToArray();
            _keyframes = analysis.KeyframesMs as long[] ?? analysis.KeyframesMs.ToArray();
            RaiseKeyframesChanged();
            var info = analysis.Info;
            video.DurationMs = info.DurationMs;
            video.VideoCodec = info.VideoCodec;
            video.AudioCodec = info.AudioCodec;
            video.Width = info.Width;
            video.Height = info.Height;
            video.AvgFps = info.AvgFps;
            video.NominalFps = info.NominalFps;
            video.IsVfr = info.IsVfr;
            video.FileSizeBytes = info.FileSizeBytes;
            video.ErrorMessage = null;
            video.UpdatedAt = DateTimeOffset.Now;
            try { await _repo.UpdateVideoAsync(video); } catch (Exception ex) { Log.Warning(ex, "保存视频分析结果失败"); }
            row.Refresh();
            DurationMs = video.DurationMs;
            RaiseCurrentVideoProps();
            if (gen != _openGeneration || !_active) { IsLoadingVideo = false; return; }

            long start = resumePosition ? Math.Clamp(video.PlaybackPositionMs, 0, Math.Max(0, DurationMs - 1)) : 0;
            if (start >= DurationMs) start = 0;
            SetCurrentTime(start);

            try
            {
                // 停止时为了不与视图互锁已经解绑，这里在开始播放前重新绑定并确认句柄已交给 libvlc（否则会弹出独立视频窗口）
                AttachPreview();
                if (_playback.Player is not null && _playback.Player.Hwnd == IntPtr.Zero)
                    Log.Warning("[Cut] 开始播放时预览区句柄尚未绑定（视频可能出现在独立窗口中）");
                _playback.Open(video.FilePath, start, PlaybackSpeeds.All[_selectedSpeedIndex]);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "播放器打开失败 {File}", video.FilePath);
                _loadError = "播放器打开失败：" + ex.Message;
                IsLoadingVideo = false;
                SetStatus(_loadError, StatusTone.Error);
                RaiseCurrentVideoProps();
                return;
            }

            IsLoadingVideo = false;
            _autosaveAccum = 0;
            if (!_pollTimer.IsEnabled) _pollTimer.Start();

            // 生成/读取缓存的音频波形：视频（有音轨）与纯音频都生成，铺在进度条轨道上；无音轨视频跳过
            if (video.IsAudioOnly || !string.IsNullOrWhiteSpace(video.AudioCodec))
            {
                string audioPath = video.FilePath;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var wave = await _waveform.GenerateWaveformAsync(audioPath);
                        if (string.IsNullOrEmpty(wave)) return;
                        _ = _dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_active || _current is null || !string.Equals(_current.FilePath, audioPath, StringComparison.OrdinalIgnoreCase)) return;
                            WaveformImage = ImageLoader.Load(wave, 1400);
                        }));
                    }
                    catch (Exception ex) { Log.Debug(ex, "加载音频波形失败"); }
                });
            }

            if (start > 500)
                SetStatus($"已从上次位置 {TimeFormatter.Format(start)} 继续", StatusTone.Info);
            else
                SetStatus("", StatusTone.Info);
        }
        finally
        {
            _openLock.Release();
        }
    }

    private void OnPlaybackStateChanged()
    {
        bool playing = _playback.IsPlaying;
        if (IsPlaying != playing)
        {
            IsPlaying = playing;
            if (!playing)
            {
                // 暂停/结束/停止：落一次进度
                PersistProgress();
            }
        }
        if (playing && IsLoadingVideo) IsLoadingVideo = false;
        if (playing && CurrentTimeMs > _playback.CurrentTimeMs + 1500)
        {
            // 从上次位置恢复时，播放器实际时间可能略小于记录的起点
            SetCurrentTime(_playback.CurrentTimeMs);
        }
    }

    private void OnMediaEnded()
    {
        if (!_active) return;
        IsPlaying = false;
        if (DurationMs > 0) SetCurrentTime(DurationMs);
        SetStatus("播放结束", StatusTone.Info);
        PersistProgress();
    }

    private void OnPollTick()
    {
        if (!_active || _isScrubbing || !_playback.IsPlaying) return;
        long t = _playback.CurrentTimeMs;
        if (t != CurrentTimeMs) SetCurrentTime(t);
        _autosaveAccum += 80;
        if (_settings.AutoSave && _autosaveAccum >= 2000)
        {
            _autosaveAccum = 0;
            PersistProgress();
        }
    }

    private void SetCurrentTime(long ms)
    {
        if (ms < 0) ms = 0;
        if (DurationMs > 0 && ms > DurationMs) ms = DurationMs;
        CurrentTimeMs = ms;
    }

    private void PersistProgress()
    {
        if (_current is null) return;
        _current.PlaybackPositionMs = CurrentTimeMs;
        _current.InPointMs = _inPointMs;
        _current.OutPointMs = _outPointMs;
        _current.UpdatedAt = DateTimeOffset.Now;
        var video = _current;
        _ = Task.Run(async () =>
        {
            try { await _repo.UpdateVideoAsync(video); }
            catch (Exception ex) { Log.Warning(ex, "保存播放进度失败"); }
        });
    }

    private void PersistMarks()
    {
        if (_current is null) return;
        _current.InPointMs = _inPointMs;
        _current.OutPointMs = _outPointMs;
        _current.PlaybackPositionMs = CurrentTimeMs;
        _current.UpdatedAt = DateTimeOffset.Now;
        var video = _current;
        _ = Task.Run(async () =>
        {
            try { await _repo.UpdateVideoAsync(video); }
            catch (Exception ex) { Log.Warning(ex, "保存标记失败"); }
        });
    }

    private bool EnsurePlayable()
    {
        if (_current is null) { SetStatus("没有正在处理的视频。", StatusTone.Warning); return false; }
        if (IsLoadingVideo) { SetStatus("视频还在分析中，请稍候…", StatusTone.Info); return false; }
        if (_loadError is not null) { SetStatus(_loadError, StatusTone.Error); return false; }
        if (!_playback.HasMedia) { SetStatus("播放器还没有准备好，请重新打开该视频。", StatusTone.Warning); return false; }
        return true;
    }

    // ===== 播放控制 =====
    private Task TogglePlayAsync()
    {
        if (!EnsurePlayable()) return Task.CompletedTask;
        if (_playback.IsPlaying)
        {
            _playback.Pause();
        }
        else
        {
            _playback.Play();
        }
        return Task.CompletedTask;
    }

    private async Task StepAsync(int direction)
    {
        if (!EnsurePlayable()) return;
        if (_isScrubbing) return;
        if (IsAudioMode)
        {
            // 音频没有视频帧：← → 每次后退 / 前进 0.2 秒（Shift + ← → 仍是 ±1 秒）
            SeekTo(CurrentTimeMs + direction * 200L, silent: false, label: direction < 0 ? "后退 0.2 秒" : "前进 0.2 秒");
            RaiseMarkProps();
            return;
        }
        long before = _playback.IsPlaying ? _playback.CurrentTimeMs : CurrentTimeMs;
        long fallback = _frames.Length >= 2 ? Math.Max(1, _frames[1] - _frames[0]) : FallbackFrameStepMs();
        long result = await _playback.StepFrameAsync(direction, _frames, fallback);
        if (!_active) return;
        SetCurrentTime(result);
        if (Math.Abs(result - before) < 1 && direction != 0 && !_playback.IsPlaying)
        {
            SetStatus(direction < 0 ? "已经是第一帧了。" : "已经是最后一帧了。", StatusTone.Info);
        }
        else
        {
            string frameInfo = _current?.IsVfr == true
                ? "变帧率：按真实帧时间戳逐帧"
                : (_current?.NominalFps > 0 ? $"{_current.NominalFps:0.###} fps" : $"{_current?.AvgFps:0.###} fps");
            SetStatus($"{(direction < 0 ? "上一帧" : "下一帧")} · {TimeFormatter.Format(result)} · {frameInfo}", StatusTone.Info);
        }
        RaiseMarkProps();
    }

    private long FallbackFrameStepMs()
    {
        if (_current is null) return 40;
        double fps = _current.NominalFps > 0 ? _current.NominalFps : (_current.AvgFps > 0 ? _current.AvgFps : 25);
        return (long)Math.Round(1000.0 / fps);
    }

    private void JumpBy(long deltaMs)
    {
        if (!EnsurePlayable()) return;
        SeekTo(CurrentTimeMs + deltaMs, silent: false, label: deltaMs < 0 ? "快退 1 秒" : "快进 1 秒");
    }

    private void SeekTo(long ms, bool silent, string? label = null)
    {
        if (!EnsurePlayable()) return;
        long target = Math.Clamp(ms, 0, DurationMs > 0 ? DurationMs : Math.Max(0, ms));
        _playback.SeekTo(target);
        SetCurrentTime(target);
        if (!silent)
            SetStatus($"{(label is null ? "定位" : label)} → {TimeFormatter.Format(target)}", StatusTone.Info);
    }

    // ===== 时间轴交互（由 TimelineControl 调用）=====
    public void ScrubStart()
    {
        if (!EnsurePlayable()) return;
        _isScrubbing = true;
        _wasPlayingBeforeScrub = _playback.IsPlaying;
        if (_playback.IsPlaying) _playback.Pause();
        _pendingScrubMs = CurrentTimeMs;
        _lastScrubSeekTick = 0;
    }

    public void ScrubTo(long ms)
    {
        if (!_isScrubbing) return;
        long target = Math.Clamp(ms, 0, DurationMs);
        _pendingScrubMs = target;
        SetCurrentTime(target);
        long now = Environment.TickCount64;
        if (now - _lastScrubSeekTick >= 60 || _lastScrubSeekTick == 0)
        {
            _lastScrubSeekTick = now;
            if (_playback.HasMedia) _playback.SeekTo(target);
        }
    }

    public void ScrubEnd(long ms)
    {
        if (!_isScrubbing) return;
        long target = Math.Clamp(ms, 0, DurationMs);
        _isScrubbing = false;
        SetCurrentTime(target);
        if (_playback.HasMedia) _playback.SeekTo(target);
        if (_wasPlayingBeforeScrub && _playback.IsPaused)
        {
            _wasPlayingBeforeScrub = false;
            _playback.Play();
        }
        else
        {
            _wasPlayingBeforeScrub = false;
            PersistProgress();
        }
        SetStatus($"已定位 → {TimeFormatter.Format(target)}", StatusTone.Info);
    }

    public void DragIn(long ms)
    {
        if (_current is null || _loadError is not null) return;
        long clamped = Math.Clamp(ms, 0, DurationMs);
        if (_outPointMs.HasValue && clamped >= _outPointMs.Value) clamped = Math.Max(0, _outPointMs.Value - 1);
        ApplyMarks(clamped, _outPointMs);
        SetStatus($"调整入点 → {TimeFormatter.Format(clamped)}" + (_outPointMs.HasValue ? $" · 区间 {TimeFormatter.FormatDurationText(_outPointMs.Value - clamped)}" : ""), StatusTone.Info);
    }

    public void DragOut(long ms)
    {
        if (_current is null || _loadError is not null || !_inPointMs.HasValue) return;
        long clamped = Math.Clamp(ms, 0, DurationMs);
        if (clamped <= _inPointMs.Value) clamped = Math.Min(DurationMs, _inPointMs.Value + 1);
        ApplyMarks(_inPointMs, clamped);
        SetStatus($"调整出点 → {TimeFormatter.Format(clamped)} · 区间 {TimeFormatter.FormatDurationText(clamped - _inPointMs.Value)}", StatusTone.Info);
    }

    public void DragEnded(long previewMs)
    {
        PersistMarks();
        if (_playback.HasMedia && !IsPlaying) _playback.SeekTo(Math.Clamp(previewMs, 0, DurationMs));
        if (_inPointMs.HasValue && _outPointMs.HasValue)
            SetStatus($"区间 {TimeFormatter.Format(_inPointMs.Value)} – {TimeFormatter.Format(_outPointMs.Value)}（{TimeFormatter.FormatDurationText(_outPointMs.Value - _inPointMs.Value)}）· 按 Enter 加入列表", StatusTone.Success);
        else if (_inPointMs.HasValue)
            SetStatus($"入点 {TimeFormatter.Format(_inPointMs.Value)} · 按 O 设置出点", StatusTone.Success);
    }

    public void RequestSeek(long ms) => SeekTo(ms, silent: true);

    /// <summary>点击波形定位后在状态栏显示定位结果。</summary>
    public void ShowSeekStatus(long ms) => SetStatus($"已定位 → {TimeFormatter.Format(ms)}", StatusTone.Info);

    public void RequestWheelSeek(int steps) => JumpBy(steps * 1000L);

    // ===== 标记 =====
    public void SetIn()
    {
        if (!EnsurePlayable()) return;
        long t = Math.Clamp(CurrentTimeMs, 0, Math.Max(0, DurationMs > 0 ? DurationMs - 1 : 0));
        bool clearedOut = false;
        long? newOut = _outPointMs;
        if (newOut.HasValue && newOut.Value <= t)
        {
            newOut = null;
            clearedOut = true;
        }
        ApplyMarks(t, newOut);
        string msg = $"已设置入点 {TimeFormatter.Format(t)}";
        if (clearedOut) msg += "（原出点不晚于新入点，已一并清除）";
        if (newOut.HasValue) msg += $" · 区间 {TimeFormatter.FormatDurationText(newOut.Value - t)} · 按 Enter 加入列表";
        else msg += " · 按 O 设置出点";
        SetStatus(msg, clearedOut ? StatusTone.Warning : StatusTone.Success);
        PersistMarks();
    }

    public void SetOut()
    {
        if (!EnsurePlayable()) return;
        long t = Math.Clamp(CurrentTimeMs, 0, Math.Max(0, DurationMs));
        if (!_inPointMs.HasValue)
        {
            SetStatus("还没有入点：先按 I 标记起点，再按 O 标记终点。", StatusTone.Warning);
            return;
        }
        long inMs = _inPointMs.Value;
        if (t <= inMs)
        {
            SetStatus($"出点必须晚于入点（入点 {TimeFormatter.FormatCompact(inMs)}，当前 {TimeFormatter.FormatCompact(t)}）。继续播放到更晚的位置再按 O。", StatusTone.Warning);
            return;
        }
        ApplyMarks(inMs, t);
        SetStatus($"已设置出点 {TimeFormatter.Format(t)} · 区间 {TimeFormatter.FormatDurationText(t - inMs)} · 按 Enter 加入列表", StatusTone.Success);
        PersistMarks();
    }

    public void CancelMark()
    {
        if (!_inPointMs.HasValue && !_outPointMs.HasValue)
        {
            SetStatus("当前没有进行中的标记。", StatusTone.Info);
            return;
        }
        ApplyMarks(null, null);
        SetStatus("已取消标记（入点与出点已清除）。", StatusTone.Info);
        PersistMarks();
    }

    private void ClearIn()
    {
        if (!_inPointMs.HasValue && !_outPointMs.HasValue) return;
        bool hadOut = _outPointMs.HasValue;
        ApplyMarks(null, null);
        SetStatus(hadOut ? "已清除入点（出点依赖入点，一并清除）。" : "已清除入点。", StatusTone.Info);
        PersistMarks();
    }

    private void ClearOut()
    {
        if (!_outPointMs.HasValue) return;
        ApplyMarks(_inPointMs, null);
        SetStatus("已清除出点，入点保留。", StatusTone.Info);
        PersistMarks();
    }

    // ===== 片段：Enter 直接加入列表 / 点击卡片编辑 =====
    private async Task ConfirmClipAsync()
    {
        if (!EnsurePlayable() || IsExporting) return;
        var validation = ClipRangeValidator.Validate(_inPointMs, _outPointMs, DurationMs);
        if (!validation.IsValid)
        {
            SetStatus(validation.Message, StatusTone.Warning);
            return;
        }

        var video = _current!;
        long inMs = _inPointMs!.Value;
        long outMs = _outPointMs!.Value;
        if (_playback.IsPlaying) _playback.Pause();

        // Enter 直接加入待导出列表：默认带上次选中的标签（或默认预设），不再弹出确认窗；点击右侧卡片再修改标签
        List<TagDefinition> selectedTags;
        try
        {
            selectedTags = await ResolveDefaultTagsAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "读取标签失败");
            SetStatus("读取标签失败：" + ex.Message, StatusTone.Error);
            return;
        }

        var plan = video.IsAudioOnly
            ? AudioClipPlanner.Plan(inMs, outMs, DurationMs)
            : KeyframeExportPlanner.Plan(inMs, outMs, _keyframes, DurationMs);
        int number = Math.Max(1, video.NextClipNumber);
        var now = DateTimeOffset.Now;
        var clip = new ClipItem
        {
            Id = Guid.NewGuid().ToString("N"),
            VideoId = video.Id,
            Number = number,
            StartMs = inMs,
            EndMs = outMs,
            ActualStartMs = plan.ActualStartMs,
            ActualEndMs = plan.ActualEndMs,
            FileName = BuildFileNameFor(video, selectedTags, number),
            ExportStatus = ClipExportStatus.NotExported,
            CreatedAt = now,
            UpdatedAt = now,
            Tags = selectedTags
        };

        try
        {
            await _repo.AddClipAsync(clip, selectedTags.Select(t => t.Id).ToList());
            video.NextClipNumber = number + 1;
            video.Status = VideoStatus.InProgress;
            video.ResultKind = VideoResultKind.None;
            video.OutputFilePath = null;
            video.CompletedAt = null;
            video.ErrorMessage = null;
            video.InPointMs = null;
            video.OutPointMs = null;
            video.UpdatedAt = now;
            await _repo.UpdateVideoAsync(video);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存片段失败");
            SetStatus("保存片段失败：" + ex.Message, StatusTone.Error);
            return;
        }
        Log.Debug("[Cut] 片段 #{Number} 已直接加入待导出列表", number);

        _clips.Add(clip);
        var card = new ClipCardViewModel(clip);
        InsertCardSorted(card);
        RaiseClipProps();
        ApplyMarks(null, null);
        _currentRow?.Refresh();
        RaiseCurrentVideoProps();
        GenerateClipThumbnail(video, clip);

        var overlaps = _clips.Where(c => c.Id != clip.Id && KeyframeExportPlanner.RangesOverlap(clip.StartMs, clip.EndMs, c.StartMs, c.EndMs)).OrderBy(c => c.Number).ToList();
        string message = $"已加入待导出列表：{clip.Number:000} · {clip.FileName}（{TimeFormatter.FormatDurationText(clip.DurationMs)}）· 点击卡片可修改标签";
        if (overlaps.Count > 0)
            message += " · 注意：与 " + string.Join("、", overlaps.Select(c => $"#{c.Number:000}")) + " 重叠";
        SetStatus(message, overlaps.Count > 0 ? StatusTone.Warning : StatusTone.Success);
    }

    private static string BuildFileNameFor(VideoItem video, IEnumerable<TagDefinition> tags, int number)
        => FileNameService.BuildClipFileName(video.BaseName, tags.Where(t => t.IncludeInFileName).Select(t => t.Name), number, video.Extension);

    /// <summary>Enter 直接加入时使用的标签：上次选择 → 默认预设 → 空。</summary>
    private async Task<List<TagDefinition>> ResolveDefaultTagsAsync()
    {
        var all = (await _repo.GetTagsAsync()).ToList();
        var byId = all.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
        var selected = _settings.LastSelectedTagIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        if (selected.Count == 0 && !string.IsNullOrWhiteSpace(_settings.DefaultTagPresetId))
        {
            var presets = await _repo.GetPresetsAsync();
            var def = presets.FirstOrDefault(p => p.Id == _settings.DefaultTagPresetId);
            if (def is not null) selected = def.TagIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }
        return selected;
    }

    /// <summary>在片段编辑窗口里直接新建标签：写入数据库并返回新标签（同名标签直接复用）。</summary>
    private async Task<TagDefinition?> CreateTagAsync(string name)
    {
        var all = (await _repo.GetTagsAsync()).ToList();
        var existing = all.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return existing;
        string[] palette = { "#8B5CF6", "#38BDF8", "#34D399", "#F59E0B", "#2DD4BF", "#6366F1", "#FBBF24", "#F472B6", "#FB7185", "#C084FC", "#94A3B8" };
        var tag = new TagDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            ColorHex = palette[all.Count % palette.Length],
            SortOrder = all.Count == 0 ? 0 : all.Max(t => t.SortOrder) + 1,
            IncludeInFileName = true
        };
        await _repo.AddTagAsync(tag);
        return tag;
    }

    private void GenerateClipThumbnail(VideoItem video, ClipItem clip)
    {
        // 缩略图：后台生成，不阻塞界面（纯音频素材没有视频帧，不生成缩略图）
        if (video.IsAudioOnly) return;
        string filePath = video.FilePath;
        string clipId = clip.Id;
        long thumbMs = clip.StartMs;
        _ = Task.Run(async () =>
        {
            try
            {
                var thumb = await _thumbnails.GenerateThumbnailAsync(filePath, thumbMs, clipId);
                if (string.IsNullOrEmpty(thumb)) return;
                clip.ThumbnailPath = thumb;
                clip.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateClipAsync(clip, null);
                _ = _dispatcher.BeginInvoke(new Action(() =>
                {
                    var target = Clips.FirstOrDefault(c => c.Id == clip.Id);
                    target?.RefreshAll();
                }));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "生成缩略图失败");
            }
        });
    }

    /// <summary>点击右侧片段卡片（或「编辑」按钮）：打开编辑窗口修改标签 / 文件名。</summary>
    private async Task EditClipAsync(ClipCardViewModel? card)
    {
        if (card is null || _current is null || IsExporting) return;
        if (!EnsurePlayable()) return;
        if (_playback.IsPlaying) _playback.Pause();

        var video = _current;
        var clip = card.Clip;
        List<TagDefinition> tags;
        List<TagPreset> presets;
        try
        {
            tags = (await _repo.GetTagsAsync()).ToList();
            presets = (await _repo.GetPresetsAsync()).ToList();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "读取标签失败");
            SetStatus("读取标签失败：" + ex.Message, StatusTone.Error);
            return;
        }

        var plan = video.IsAudioOnly
            ? AudioClipPlanner.Plan(clip.StartMs, clip.EndMs, DurationMs)
            : KeyframeExportPlanner.Plan(clip.StartMs, clip.EndMs, _keyframes, DurationMs);
        var others = _clips.Where(c => c.Id != clip.Id).ToList();
        var vm = new ClipConfirmViewModel(video, clip, plan, tags, presets, _settings, DurationMs, others, CreateTagAsync);
        Log.Debug("[Cut] 打开片段编辑窗 #{Number}", clip.Number);
        bool saved = _dialogs.ShowClipConfirm(vm);
        Log.Debug("[Cut] 片段编辑窗返回 {Saved}", saved);
        if (!saved)
        {
            SetStatus("已取消修改。", StatusTone.Info);
            return;
        }

        var selectedTags = vm.SelectedTags.ToList();
        clip.Tags = selectedTags;
        // 已成功导出的片段不改文件名，避免与已导出文件不一致；未导出片段按新标签重算文件名
        if (!clip.IsExported) clip.FileName = BuildFileNameFor(video, selectedTags, clip.Number);
        clip.UpdatedAt = DateTimeOffset.Now;
        try
        {
            await _repo.UpdateClipAsync(clip, selectedTags.Select(t => t.Id).ToList());
        }
        catch (Exception ex)
        {
            Log.Error(ex, "保存片段修改失败");
            SetStatus("保存片段修改失败：" + ex.Message, StatusTone.Error);
            return;
        }
        if (vm.RememberSelection)
        {
            _settings.LastSelectedTagIds = selectedTags.Select(t => t.Id).ToList();
            try { await _settingsService.SaveAsync(_settings); }
            catch (Exception ex) { Log.Warning(ex, "保存上次标签选择失败"); }
        }
        card.RefreshAll();
        RaiseClipProps();
        SetStatus($"已更新片段 {clip.Number:000}：{clip.FileName}", StatusTone.Success);
    }

    private void InsertCardSorted(ClipCardViewModel card)
    {
        int index = 0;
        while (index < Clips.Count && Clips[index].Number < card.Number) index++;
        Clips.Insert(index, card);
    }

    // ===== 片段卡片操作 =====
    private async Task DeleteClipAsync(ClipCardViewModel? card)
    {
        if (card is null || IsExporting) return;
        Log.Debug("[Cut] 请求删除片段 #{Number}，准备弹出确认框", card.Number);
        string message = $"确定删除片段 {card.NumberText}「{card.FileName}」吗？\n\n" +
                         (card.IsExported
                             ? "该片段此前已成功导出：输出文件夹里的文件会保留，不会被删除。删除后编号不会重排。"
                             : "删除后编号不会重排，后续确认的片段继续按原编号递增。");
        bool deleteOk = _dialogs.Confirm("删除片段", message, "删除", "取消", danger: true);
        Log.Debug("[Cut] 删除确认框返回 {Ok}", deleteOk);
        if (!deleteOk) return;
        try
        {
            await _repo.DeleteClipAsync(card.Clip.Id);
            Log.Debug("[Cut] 片段 #{Number} 已从数据库删除", card.Number);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "删除片段失败");
            SetStatus("删除片段失败：" + ex.Message, StatusTone.Error);
            return;
        }
        _clips.RemoveAll(c => c.Id == card.Id);
        Clips.Remove(card);
        if (!string.IsNullOrEmpty(card.Clip.ThumbnailPath))
        {
            try { if (File.Exists(card.Clip.ThumbnailPath)) File.Delete(card.Clip.ThumbnailPath); } catch { /* 忽略 */ }
        }
        if (_current is not null && _current.Status == VideoStatus.Completed && _current.ResultKind != VideoResultKind.None)
        {
            _current.Status = VideoStatus.InProgress;
            _current.ResultKind = VideoResultKind.None;
            _current.OutputFilePath = null;
            _current.CompletedAt = null;
            _current.UpdatedAt = DateTimeOffset.Now;
            try { await _repo.UpdateVideoAsync(_current); } catch (Exception ex) { Log.Warning(ex, "重置视频完成状态失败"); }
            _currentRow?.Refresh();
            await RefreshTaskStatsAsync();
            RaiseCurrentVideoProps();
        }
        RaiseClipProps();
        RaiseCurrentVideoProps();
        SetStatus($"已删除片段 {card.NumberText}（编号不重排；其余片段保持原编号）", StatusTone.Info);
    }

    private void SelectClip(ClipCardViewModel? card)
    {
        if (card is null || _current is null) return;
        if (!EnsurePlayable()) return;
        SeekTo(card.Clip.StartMs, silent: true);
        SetStatus($"已定位到片段 {card.NumberText} 开始 · {TimeFormatter.Format(card.Clip.StartMs)} – {TimeFormatter.Format(card.Clip.EndMs)}", StatusTone.Info);
    }

    private async Task RetryClipAsync(ClipCardViewModel? card)
    {
        if (card is null || IsExporting) return;
        var target = _clips.FirstOrDefault(c => c.Id == card.Id);
        if (target is null) return;
        await RunCompletionAsync(new[] { target }, _pendingKeepOriginal);
    }

    // ===== 完成当前视频 / 导出 =====
    private VideoRowViewModel? GetNextRow()
    {
        if (_currentRow is null) return null;
        int idx = Videos.IndexOf(_currentRow);
        return idx >= 0 && idx + 1 < Videos.Count ? Videos[idx + 1] : null;
    }

    private bool _pendingKeepOriginal;

    /// <summary>保留原片段：完整原视频 + 已筛选片段一起导出到「_处理后」，全部成功才标记 full_saved / 已完成。</summary>
    private Task CompleteKeepOriginalAsync() => CompleteWithModeAsync(keepOriginal: true);

    /// <summary>放弃原片段：只把已筛选片段导出到「_处理后」，全部成功才标记 trimmed / 已完成；没有筛选片段则不允许放弃。</summary>
    private Task CompleteDropOriginalAsync() => CompleteWithModeAsync(keepOriginal: false);

    private async Task CompleteWithModeAsync(bool keepOriginal)
    {
        if (_current is null || IsExporting) return;
        if (IsLoadingVideo) { SetStatus("视频还在分析中，请稍候再导出。", StatusTone.Info); return; }
        if (_loadError is not null)
        {
            SetStatus("当前视频无法读取，不能导出。请在左侧列表切换到其他视频。", StatusTone.Error);
            return;
        }

        _pendingKeepOriginal = keepOriginal;
        // 放弃原片段始终允许：没有筛选片段时原视频留在原文件夹、新文件夹不产生任何文件，同样算粗剪完成
        await RunCompletionAsync(_clips.OrderBy(c => c.Number).ToList(), keepOriginal);
    }

    /// <summary>
    /// 统一完成流程：
    /// - 先导出 targets 中尚未成功导出的筛选片段（Stream Copy）；
    /// - 若 keepOriginal = true，再把原视频原样复制到「_处理后」并校验（只读原文件，不移动/重命名/删除）；
    /// - 只有「所有筛选片段都已导出且文件存在」+（保留模式）「完整视频复制校验成功」，才标记完成并写入 trimmed / full_saved；
    /// - 任何失败 / 取消都保持未完成（处理中），可再次点击「保留 / 放弃」或重试缺失片段恢复。
    /// </summary>
    private async Task RunCompletionAsync(IReadOnlyList<ClipItem> targets, bool keepOriginal)
    {
        if (_current is null || IsExporting) return;
        var source = _current;

        var outputDir = _project.OutputDirectory;
        if (string.IsNullOrWhiteSpace(outputDir))
        {
            SetStatus("还没有设置输出文件夹，请返回首页选择输入文件夹后再导出。", StatusTone.Error);
            return;
        }
        outputDir = PathSafety.NormalizeDirectory(outputDir);
        if (PathSafety.AreSameDirectory(outputDir, Path.GetDirectoryName(source.FilePath) ?? ""))
        {
            SetStatus("输出文件夹不能和原视频所在文件夹相同（原文件夹必须保持原样）。", StatusTone.Error);
            return;
        }
        if (!File.Exists(source.FilePath))
        {
            SetStatus("找不到原视频文件，无法导出：" + source.FilePath, StatusTone.Error);
            return;
        }

        // 恢复保护：已标记导出但磁盘文件缺失的片段重置为失败，允许本次重新导出
        bool anyReset = false;
        foreach (var clip in _clips.Where(c => c.ExportStatus == ClipExportStatus.Exported &&
                     (string.IsNullOrWhiteSpace(c.ExportedPath) || !File.Exists(c.ExportedPath))))
        {
            clip.ExportStatus = ClipExportStatus.Failed;
            clip.ExportError = "导出文件不存在，正在重新导出";
            clip.ExportedPath = null;
            clip.ExportedAt = null;
            clip.TempPath = null;
            clip.UpdatedAt = DateTimeOffset.Now;
            try { await _repo.UpdateClipAsync(clip, null); } catch (Exception ex) { Log.Warning(ex, "重置缺失片段状态失败"); }
            anyReset = true;
        }
        if (anyReset) { try { await ReloadClipsAsync(); } catch (Exception ex) { Log.Warning(ex, "重载片段失败"); } }

        var targetIds = new HashSet<string>(targets.Select(t => t.Id), StringComparer.OrdinalIgnoreCase);
        var exportTargets = _clips
            .Where(c => targetIds.Contains(c.Id) && c.ExportStatus != ClipExportStatus.Exported)
            .OrderBy(c => c.Number)
            .ToList();

        // 放弃原片段且没有待导出的片段（没有 IO 片段，或筛选片段此前已全部导出）：无需弹出导出遮罩，直接标记粗剪完成
        bool allClipsReady = _clips.All(c =>
            c.ExportStatus == ClipExportStatus.Exported &&
            !string.IsNullOrWhiteSpace(c.ExportedPath) && File.Exists(c.ExportedPath));
        if (!keepOriginal && exportTargets.Count == 0 && allClipsReady)
        {
            await FinalizeCompletionAsync(source, keepOriginal: false, fullResult: null, adjustedCount: 0);
            return;
        }

        if (_playback.IsPlaying) _playback.Pause();
        _autoAdvanceTimer.Stop();
        ShowExportResult = false;
        ExportFailures.Clear();
        HasExportFailures = false;

        _exportCts = new CancellationTokenSource();
        ActiveExportTaskInternal = null;
        ExportOverlayTitle = keepOriginal
            ? (exportTargets.Count > 0 ? "正在导出筛选片段并保留原视频" : "正在保留原视频")
            : "正在导出筛选片段（Stream Copy）";
        IsExporting = true;
        CanCancelExport = true;
        ExportOverallPercent = 0;
        ExportClipPercent = 0;
        ExportStatusText = "准备导出…";
        ExportFileName = "";
        ExportDetailText = exportTargets.Count > 0 ? $"0 / {exportTargets.Count}" : "1 / 1";
        SetStatus(exportTargets.Count > 0
            ? $"开始导出 {exportTargets.Count} 个筛选片段（Stream Copy，不重新编码）…"
            : "开始把原视频完整复制到「_处理后」文件夹…", StatusTone.Info);

        ExportBatchResult? result = null;
        FullVideoExportResult? fullResult = null;
        bool fullAttempted = false;
        string? unexpectedError = null;
        bool wasCancelled = false;

        try
        {
            if (exportTargets.Count > 0)
            {
                var progress = new Progress<ExportProgress>(p =>
                {
                    if (!IsExporting) return;
                    ExportOverallPercent = Math.Clamp(p.OverallFraction * 100, 0, 100);
                    ExportClipPercent = Math.Clamp(p.ClipFraction * 100, 0, 100);
                    int current = p.Status == ClipExportStatus.Exported ? p.CompletedCount : p.CompletedCount + 1;
                    current = Math.Clamp(current, 1, Math.Max(1, p.TotalCount));
                    ExportDetailText = $"第 {current} / {p.TotalCount} 个 · 片段 #{p.ClipNumber:000}";
                    ExportFileName = p.FileName;
                    if (!string.IsNullOrWhiteSpace(p.Message)) ExportStatusText = p.Message;
                });
                var task = _exporter.ExportBatchAsync(source, exportTargets, outputDir, progress, _exportCts.Token);
                ActiveExportTaskInternal = task;
                result = await task;
                wasCancelled = result?.WasCancelled ?? false;
            }

            // 以数据库为准刷新片段状态
            try { await ReloadClipsAsync(); } catch (Exception ex) { Log.Warning(ex, "导出后刷新片段失败"); }

            var unresolvedNow = _clips.Where(c =>
                c.ExportStatus != ClipExportStatus.Exported ||
                string.IsNullOrWhiteSpace(c.ExportedPath) || !File.Exists(c.ExportedPath)).ToList();
            if (unresolvedNow.Count == 0 && keepOriginal)
            {
                // 所有筛选片段已就绪 → 复制完整原视频并校验
                fullAttempted = true;
                ExportOverlayTitle = "正在保留原视频";
                ExportOverallPercent = 0;
                ExportClipPercent = 0;
                ExportStatusText = "准备完整保留原视频…";
                ExportFileName = source.FileName;
                ExportDetailText = "1 / 1";
                var fullProgress = new Progress<ExportProgress>(p =>
                {
                    if (!IsExporting) return;
                    ExportOverallPercent = Math.Clamp(p.OverallFraction * 100, 0, 100);
                    ExportClipPercent = Math.Clamp(p.ClipFraction * 100, 0, 100);
                    if (!string.IsNullOrWhiteSpace(p.FileName)) ExportFileName = p.FileName;
                    if (!string.IsNullOrWhiteSpace(p.Message)) ExportStatusText = p.Message;
                });
                var fullTask = _fullExporter.ExportFullAsync(source, outputDir, fullProgress, _exportCts.Token);
                ActiveExportTaskInternal = fullTask;
                fullResult = await fullTask;
            }
        }
        catch (OperationCanceledException)
        {
            wasCancelled = true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "导出/保留流程异常");
            unexpectedError = ex.Message;
        }
        finally
        {
            ActiveExportTaskInternal = null;
            _exportCts?.Dispose();
            _exportCts = null;
        }

        IsExporting = false;
        CanCancelExport = false;
        if (!_active) return;

        try { await ReloadClipsAsync(); } catch (Exception ex) { Log.Warning(ex, "导出后刷新片段失败"); }

        var unresolved = _clips.Where(c =>
            c.ExportStatus != ClipExportStatus.Exported ||
            string.IsNullOrWhiteSpace(c.ExportedPath) || !File.Exists(c.ExportedPath))
            .OrderBy(c => c.Number).ToList();
        bool allClipsExported = unresolved.Count == 0;
        bool fullOk = !keepOriginal || (fullResult?.Success == true &&
                      !string.IsNullOrWhiteSpace(fullResult.OutputPath) && File.Exists(fullResult.OutputPath));
        bool fullCancelled = keepOriginal && fullAttempted && (fullResult?.Cancelled ?? false);

        int success = result?.SuccessCount ?? 0;
        int failed = result?.FailedCount ?? 0;
        int cancelled = result?.CancelledCount ?? 0;
        int already = result?.AlreadyExportedCount ?? 0;
        var adjusted = result?.Items.Where(i => i.Success && i.FileNameAdjusted).ToList() ?? new List<ClipExportResult>();

        source.UpdatedAt = DateTimeOffset.Now;

        // ---------- 情形 1：片段未全部导出 → 保持未完成，展示结果面板 ----------
        if (!allClipsExported)
        {
            bool clipCancelled = wasCancelled || unresolved.Any(c => c.ExportStatus == ClipExportStatus.Cancelled);
            source.Status = VideoStatus.InProgress;
            source.ResultKind = VideoResultKind.None;
            source.OutputFilePath = null;
            source.CompletedAt = null;
            source.ErrorMessage = clipCancelled
                ? "导出已取消，仍有片段未导出，可重新点击「保留 / 放弃」恢复"
                : $"有 {Math.Max(1, unresolved.Count)} 个片段未成功导出，可重试恢复";
            if (!string.IsNullOrEmpty(unexpectedError)) source.ErrorMessage += "（" + unexpectedError + "）";
            try { await _repo.UpdateVideoAsync(source); } catch (Exception ex) { Log.Warning(ex, "保存视频状态失败"); }
            _currentRow?.Refresh();
            RaiseCurrentVideoProps();
            await RefreshTaskStatsAsync();

            ExportResultTitle = clipCancelled ? "导出已取消" : "导出完成，但仍有片段未成功";
            ExportFailures.Clear();
            foreach (var c in unresolved) ExportFailures.Add(new ExportFailureViewModel(c));
            HasExportFailures = ExportFailures.Count > 0;
            RemainingFailedCount = unresolved.Count;
            ExportResultSummary = $"本次成功 {success} 个 · 失败 {failed} 个 · 取消 {cancelled} 个" +
                                  (already > 0 ? $" · 跳过已导出 {already} 个" : "") +
                                  $" · 当前仍未成功 {unresolved.Count} 个";
            if (!string.IsNullOrEmpty(result?.BatchError)) ExportResultSummary += $"\n批次错误：{result.BatchError}";
            if (!string.IsNullOrEmpty(unexpectedError)) ExportResultSummary += $"\n异常：" + unexpectedError;
            ExportResultAdjustedText = adjusted.Count > 0
                ? "文件名冲突，以下片段已自动追加后缀（未覆盖已有文件）：" + string.Join("；", adjusted.Select(a => $"{a.RequestedFileName} → {a.FinalFileName}"))
                : "";
            ExportResultNextText = GetNextRow() is not null || NextVideoProvider is not null ? "进入下一个视频" : "返回首页";
            ShowExportResult = true;
            SetStatus(clipCancelled
                ? "导出已取消：已完成的片段完整保留，未开始的片段标记为已取消，可稍后重新导出。"
                : $"导出结束：{unresolved.Count} 个片段未成功，可在列表中单独重新导出。",
                clipCancelled ? StatusTone.Warning : StatusTone.Error);
            return;
        }

        // ---------- 情形 2：保留模式但完整视频复制失败 / 取消 → 保持未完成 ----------
        if (keepOriginal && !fullOk)
        {
            source.Status = VideoStatus.InProgress;
            source.ResultKind = VideoResultKind.None;
            source.OutputFilePath = null;
            source.CompletedAt = null;
            source.ErrorMessage = fullCancelled
                ? "已取消保留原视频，原文件未受影响；可再次点击「保留」恢复（已导出的片段不会重复导出）"
                : (fullResult?.Error ?? unexpectedError ?? "完整保留原视频失败，可再次点击「保留」恢复");
            try { await _repo.UpdateVideoAsync(source); } catch (Exception ex) { Log.Warning(ex, "保存保留失败状态失败"); }
            _currentRow?.Refresh();
            RaiseCurrentVideoProps();
            await RefreshTaskStatsAsync();
            ShowToastNow("✗ " + source.ErrorMessage, true);
            SetStatus(source.ErrorMessage, fullCancelled ? StatusTone.Warning : StatusTone.Error);
            return;
        }

        // ---------- 情形 3：必要导出全部成功 → 才标记完成 ----------
        await FinalizeCompletionAsync(source, keepOriginal, fullResult, adjusted.Count);
    }

    /// <summary>所有必要导出都成功并落盘后写入完成状态：保留 → full_saved；放弃 → trimmed，然后自动进入下一个视频。</summary>
    private async Task FinalizeCompletionAsync(VideoItem source, bool keepOriginal, FullVideoExportResult? fullResult, int adjustedCount)
    {
        int exportedTotal = _clips.Count(c =>
            c.ExportStatus == ClipExportStatus.Exported &&
            !string.IsNullOrWhiteSpace(c.ExportedPath) && File.Exists(c.ExportedPath));

        source.Status = VideoStatus.Completed;
        source.ResultKind = keepOriginal ? VideoResultKind.FullSaved : VideoResultKind.Trimmed;
        source.OutputFilePath = keepOriginal
            ? fullResult?.OutputPath
            : _clips.OrderBy(c => c.Number)
                .FirstOrDefault(c => c.ExportStatus == ClipExportStatus.Exported && !string.IsNullOrWhiteSpace(c.ExportedPath))?.ExportedPath;
        source.CompletedAt = DateTimeOffset.Now;
        source.ErrorMessage = null;
        source.UpdatedAt = DateTimeOffset.Now;
        try { await _repo.UpdateVideoAsync(source); } catch (Exception ex) { Log.Warning(ex, "保存视频完成状态失败"); }
        _currentRow?.Refresh();
        RaiseCurrentVideoProps();
        await RefreshTaskStatsAsync();

        string summary;
        if (keepOriginal)
        {
            summary = exportedTotal > 0
                ? $"已保留原片段：完整视频 + {exportedTotal} 个筛选片段全部成功导出到「_处理后」· 标记 full_saved"
                : $"已保留原片段：完整视频已成功导出到「_处理后」· 标记 full_saved";
            if (fullResult?.FileNameAdjusted == true) summary += $"（原视频重名，已另存为 {fullResult.FinalFileName}）";
        }
        else
        {
            summary = exportedTotal > 0
                ? $"已放弃原片段：{exportedTotal} 个筛选片段全部成功导出到「_处理后」· 标记 trimmed"
                : "已放弃原片段：未筛选片段，未导出任何文件（原视频留在原文件夹）· 标记 trimmed";
        }
        if (adjustedCount > 0) summary += $" · {adjustedCount} 个因重名自动改名";

        bool hasNext = GetNextRow() is not null || NextVideoProvider is not null;
        if (hasNext)
        {
            ShowToastNow("✓ " + summary + " · 即将进入下一个视频…", false);
            SetStatus(summary + " · 正在进入下一个视频…", StatusTone.Success);
            _autoAdvanceTimer.Stop();
            _autoAdvanceTimer.Start();
        }
        else
        {
            ShowToastNow("✓ " + summary + " · 全部视频已处理完成", false);
            SetStatus(summary + " · 已经是最后一个视频，全部处理完成。", StatusTone.Success);
        }
    }

    private Task? ActiveExportTaskInternal { get; set; }

    private void CancelExport()
    {
        if (!IsExporting || _exportCts is null) return;
        CanCancelExport = false;
        ExportStatusText = "正在取消：等待当前片段安全停止并清理临时文件…";
        try { _exportCts.Cancel(); } catch { /* 忽略 */ }
    }

    private async Task RetryRemainingAsync()
    {
        if (IsExporting) return;
        var targets = _clips.Where(c => c.ExportStatus != ClipExportStatus.Exported).OrderBy(c => c.Number).ToList();
        ShowExportResult = false;
        if (targets.Count == 0) { SetStatus("所有片段都已导出成功。", StatusTone.Success); return; }
        // 按上次选择的完成方式继续（保留原片段 / 放弃原片段），再次校验所有必要导出
        await RunCompletionAsync(targets, _pendingKeepOriginal);
    }

    private async Task RetryFailedItemAsync(ExportFailureViewModel? item)
    {
        if (item is null || IsExporting) return;
        var target = _clips.FirstOrDefault(c => c.Id == item.Clip.Id);
        if (target is null) return;
        ShowExportResult = false;
        await RunCompletionAsync(new[] { target }, _pendingKeepOriginal);
    }

    private async Task GoNextFromResultAsync()
    {
        ShowExportResult = false;
        if (GetNextRow() is null && NextVideoProvider is null)
        {
            _owner.NavigateHome();
            return;
        }
        await AdvanceToNextAsync();
    }

    /// <summary>
    /// 在线粗剪会话的「下一个视频」提供者：当前列表播完时由主窗口调用。
    /// 优先返回队列中下一个已下载视频；未下载则先下载；全部处理完返回 null。
    /// 本地粗剪时始终为 null，行为与原版本完全一致。
    /// </summary>
    public Func<Action<string>, Task<VideoItem?>>? NextVideoProvider { get; set; }

    /// <summary>当前粗剪会话中所有在线视频对应的下载任务 ID。</summary>
    public IReadOnlyList<string> OnlineTaskIds => _videos
        .Where(v => !string.IsNullOrWhiteSpace(v.OnlineTaskId))
        .Select(v => v.OnlineTaskId!)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    private async Task AdvanceToNextAsync()
    {
        var next = GetNextRow();
        bool onlineSession = NextVideoProvider is not null;
        if (next is null && NextVideoProvider is not null)
        {
            SetStatus("正在准备下一个在线视频…", StatusTone.Info);
            VideoItem? extra = null;
            try { extra = await NextVideoProvider(msg => SetStatus(msg, StatusTone.Info)); }
            catch (Exception ex)
            {
                Log.Error(ex, "获取下一个在线视频失败");
                SetStatus("获取下一个在线视频失败：" + ex.Message, StatusTone.Error);
                return;
            }
            if (extra is not null)
            {
                if (_videos.All(v => v.Id != extra.Id))
                {
                    _videos.Add(extra);
                    RebuildVideoRows();
                }
                next = Videos.FirstOrDefault(r => r.Video.Id == extra.Id);
            }
        }
        if (next is null)
        {
            SetStatus(onlineSession
                ? "在线队列中已没有更多可粗剪的视频（失败的下载可在「在线视频」页重试）。"
                : "已经是最后一个视频了。", StatusTone.Info);
            return;
        }
        await OpenVideoAsync(next, resumePosition: true);
    }

    // ===== 放弃当前视频 =====

    /// <summary>
    /// 放弃当前视频：先二次确认；正在导出时先安全取消；删除未导出片段记录；保留已成功导出的片段（记录 + 文件）；
    /// 把视频从当前处理队列移除；有已导出片段时保留视频记录并标记完成；在线视频释放缓存引用（不误删仍被引用的缓存）；
    /// 绝不删除原始视频文件。完成后自动加载下一个视频，没有下一个则返回首页。
    /// </summary>
    private async Task AbandonVideoAsync()
    {
        if (_current is null || IsLoadingVideo) return;
        var video = _current;
        if (IsExporting) { _autoAdvanceTimer.Stop(); }

        var exportedBefore = _clips.Count(c => c.ExportStatus == ClipExportStatus.Exported);
        string message = "确定放弃当前视频吗？该视频将从当前处理队列中移除，未导出的片段也将一并放弃。原始视频文件不会被删除。";
        if (exportedBefore > 0)
            message += $"\n\n该视频已有 {exportedBefore} 个片段成功导出：这些已导出的片段记录与磁盘文件会保留。";
        if (IsExporting)
            message += "\n\n当前正在导出：确认后会先安全取消正在进行的导出（已完成的片段不受影响）。";
        if (!_dialogs.Confirm("放弃当前视频？", message, "确认放弃", "取消", danger: true)) return;

        // 1) 正在导出：先安全取消并等待当前任务收尾（不删除任何已成功导出的文件）
        if (IsExporting)
        {
            try { _exportCts?.Cancel(); } catch { /* 忽略 */ }
            if (ActiveExportTaskInternal is not null)
            {
                try { await Task.WhenAny(ActiveExportTaskInternal, Task.Delay(8000)); } catch { /* 忽略 */ }
            }
            for (int i = 0; i < 60 && IsExporting; i++) await Task.Delay(100);
            if (IsExporting)
            {
                SetStatus("导出尚未安全停止，请稍候再试一次放弃当前视频。", StatusTone.Warning);
                return;
            }
        }
        if (_playback.IsPlaying) _playback.Pause();
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        ShowExportResult = false;
        ExportFailures.Clear();
        HasExportFailures = false;

        // 2) 以数据库为准：删除未导出片段记录，保留已导出片段
        List<ClipItem> exportedNow;
        try
        {
            var clips = await _repo.GetClipsAsync(video.Id);
            foreach (var clip in clips.Where(c => c.ExportStatus != ClipExportStatus.Exported))
            {
                await _repo.DeleteClipAsync(clip.Id);
                if (!string.IsNullOrEmpty(clip.ThumbnailPath))
                {
                    try { if (File.Exists(clip.ThumbnailPath)) File.Delete(clip.ThumbnailPath); } catch { /* 忽略 */ }
                }
            }
            exportedNow = clips.Where(c => c.ExportStatus == ClipExportStatus.Exported).ToList();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "放弃当前视频：清理未导出片段失败");
            SetStatus("放弃失败：" + ex.Message, StatusTone.Error);
            return;
        }

        // 3) 视频记录：有已导出片段则保留记录（不把放弃误标为完成，完成只能由必要导出全部成功来确认）；
        //    否则仅从任务队列移除数据库记录（原始视频文件绝不动）
        bool keepRecord = exportedNow.Count > 0;
        try
        {
            if (keepRecord)
            {
                video.InPointMs = null;
                video.OutPointMs = null;
                video.ErrorMessage = null;
                video.UpdatedAt = DateTimeOffset.Now;
                await _repo.UpdateVideoAsync(video);
            }
            else
            {
                await _repo.DeleteVideosAsync(new[] { video.Id });
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "放弃当前视频：更新视频记录失败");
            SetStatus("放弃失败：" + ex.Message, StatusTone.Error);
            return;
        }

        // 4) 在线视频：释放缓存引用（移出下载队列；缓存清理服务只清理不再被任何任务 / 视频引用的文件）
        if (video.IsOnline && !string.IsNullOrWhiteSpace(video.OnlineTaskId))
            await _owner.ReleaseOnlineTaskAsync(video.OnlineTaskId!);

        // 5) 从当前会话列表移除
        _current = null;
        _currentRow = null;
        _clips = new List<ClipItem>();
        Clips.Clear();
        WaveformImage = null;
        _videos.RemoveAll(v => v.Id == video.Id);
        RebuildVideoRows();
        ApplyMarks(null, null);
        DurationMs = 0;
        SetCurrentTime(0);
        IsPlaying = false;
        RaiseCurrentVideoProps();
        RaiseClipProps();
        await RefreshTaskStatsAsync();

        string doneText = $"已放弃「{video.FileName}」" + (exportedNow.Count > 0 ? $"（保留 {exportedNow.Count} 个已导出片段）" : "");
        Log.Information("[Cut] {Text}", doneText);
        ShowToastNow(doneText, false);
        SetStatus(doneText + " · 正在切换到下一个视频…", StatusTone.Info);
        await AdvanceAfterAbandonAsync();
    }

    /// <summary>放弃后：优先加载列表里下一个待处理 / 处理中的视频；在线会话尝试取队列下一个；都没有则返回首页。</summary>
    private async Task AdvanceAfterAbandonAsync()
    {
        var next = Videos.FirstOrDefault(r => r.Video.Status is VideoStatus.Pending or VideoStatus.InProgress)
                   ?? Videos.FirstOrDefault();
        if (next is not null)
        {
            await OpenVideoAsync(next, resumePosition: true);
            return;
        }
        if (NextVideoProvider is not null)
        {
            await AdvanceToNextAsync();
            if (_current is not null) return;
        }
        _owner.NavigateHome();
    }
}
