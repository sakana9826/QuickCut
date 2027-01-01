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
        ConfirmClipCommand = new AsyncRelayCommand(ConfirmClipAsync, () => CanControl, OnCommandError);
        DeleteClipCommand = new AsyncRelayCommand<ClipCardViewModel>(DeleteClipAsync, c => c is not null, OnCommandError);
        SelectClipCommand = new RelayCommand<ClipCardViewModel>(SelectClip, c => c is not null);
        EditClipCommand = new AsyncRelayCommand<ClipCardViewModel>(EditClipAsync, c => c is not null && CanControl, OnCommandError);
        // 保留 / 放弃只记录「原片段处理决定」（可反复修改），不触碰任何文件夹；
        // 真正的输出统一留到外层任务列表点「确认处理」时一次性完成
        KeepOriginalCommand = new RelayCommand(() => _ = SetOriginalDecisionAsync(keepOriginal: true), () => _current is not null && !IsLoadingVideo);
        DropOriginalCommand = new RelayCommand(() => _ = SetOriginalDecisionAsync(keepOriginal: false), () => _current is not null && !IsLoadingVideo);
        CyclePlayModeCommand = new RelayCommand(CyclePlayMode);
    }

    // ===== 预加载：分析结果与波形的内存缓存 =====
    // 切视频慢主要是因为每次都要重新跑 ffprobe 扫描全部帧/关键帧包，再等 FFmpeg 解码生成波形。
    // 进入粗剪页后后台预加载后面最多 10 条视频的分析结果与波形（波形同时写入磁盘缓存），切过去时直接命中缓存。
    private readonly Dictionary<string, MediaAnalysis> _analysisCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<MediaAnalysis?>> _analysisInflight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _analysisLock = new();
    private readonly Dictionary<string, ImageSource> _waveformImageCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _waveformLock = new();
    private CancellationTokenSource? _preloadCts;
    private int _preloadedCount;
    private const int PreloadAheadCount = 10;
    private const int AnalysisCacheLimit = 24;
    private const int WaveformImageCacheLimit = 16;

    /// <summary>当前粗剪会话中已预加载（分析结果已缓存）的后续视频数量。</summary>
    public int PreloadedVideoCount => Volatile.Read(ref _preloadedCount);

    private static string? AnalysisCacheKey(VideoItem video)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(video.FilePath) || !File.Exists(video.FilePath)) return null;
            var fi = new FileInfo(video.FilePath);
            return $"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
        }
        catch { return null; }
    }

    /// <summary>按文件路径 + 大小 + 修改时间缓存分析结果；同一视频的并发请求共用同一个任务，避免重复分析。</summary>
    private async Task<MediaAnalysis?> AnalyzeVideoAsync(VideoItem video)
    {
        string? key = AnalysisCacheKey(video);
        if (key is null) return await _analyzer.AnalyzeAsync(video.FilePath);
        Task<MediaAnalysis?> task;
        lock (_analysisLock)
        {
            if (_analysisCache.TryGetValue(key, out var cached)) return cached;
            if (!_analysisInflight.TryGetValue(key, out task!))
            {
                string path = video.FilePath;
                task = Task.Run<MediaAnalysis?>(async () =>
                {
                    try
                    {
                        var result = await _analyzer.AnalyzeAsync(path).ConfigureAwait(false);
                        if (result is not null)
                        {
                            lock (_analysisLock)
                            {
                                if (_analysisCache.Count >= AnalysisCacheLimit) _analysisCache.Clear();
                                _analysisCache[key] = result;
                            }
                        }
                        return result;
                    }
                    finally
                    {
                        lock (_analysisLock) _analysisInflight.Remove(key);
                    }
                });
                _analysisInflight[key] = task;
            }
        }
        return await task;
    }

    private bool IsAnalysisCached(VideoItem video)
    {
        string? key = AnalysisCacheKey(video);
        if (key is null) return false;
        lock (_analysisLock) return _analysisCache.ContainsKey(key);
    }

    /// <summary>该视频的分析结果是否已在内存缓存中（供自动化验证预加载效果）。</summary>
    public bool IsVideoPreloaded(VideoItem video) => IsAnalysisCached(video);

    /// <summary>取消尚未开始的预加载（已开始的分析/波形仍会跑完并写入缓存，供下次命中）。</summary>
    private void CancelPreload()
    {
        var old = Interlocked.Exchange(ref _preloadCts, null);
        try { old?.Cancel(); } catch { /* 忽略 */ }
    }

    /// <summary>后台预加载当前视频之后的若干条视频：先缓存分析结果（帧表/关键帧），再生成波形。</summary>
    private void SchedulePreload()
    {
        CancelPreload();
        if (!_active || _currentRow is null) return;
        int idx = Videos.IndexOf(_currentRow);
        if (idx < 0) return;
        var upcoming = Videos.Skip(idx + 1).Take(PreloadAheadCount).Select(r => r.Video).ToList();
        if (upcoming.Count == 0) return;
        Interlocked.Exchange(ref _preloadedCount, 0);
        var cts = new CancellationTokenSource();
        _preloadCts = cts;
        var ct = cts.Token;
        _ = Task.Run(async () =>
        {
            foreach (var v in upcoming)
            {
                if (ct.IsCancellationRequested || !_active) break;
                try
                {
                    if (string.IsNullOrWhiteSpace(v.FilePath) || !File.Exists(v.FilePath)) continue;
                    bool cached = IsAnalysisCached(v);
                    var analysis = await AnalyzeVideoAsync(v).ConfigureAwait(false);
                    if (!cached && analysis is not null) Interlocked.Increment(ref _preloadedCount);
                    if (ct.IsCancellationRequested) break;
                    bool hasAudio = v.IsAudioOnly || !string.IsNullOrWhiteSpace(v.AudioCodec)
                        || !string.IsNullOrWhiteSpace(analysis?.Info.AudioCodec);
                    if (hasAudio) await _waveform.GenerateWaveformAsync(v.FilePath).ConfigureAwait(false);
                }
                catch (Exception ex) { Log.Debug(ex, "预加载视频失败 {File}", v.FilePath); }
                try { await Task.Delay(120, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        });
    }

    // ===== 播放模式：播放一次 / 单条循环 / 顺序播放下一条 =====
    private string _playMode = PlaybackEndModes.Once;
    public string PlayMode => _playMode;
    public string PlayModeText => _playMode switch
    {
        PlaybackEndModes.LoopOne => "单条循环",
        PlaybackEndModes.Next => "顺序播放",
        _ => "播放一次"
    };
    public string PlayModeGlyph => _playMode switch
    {
        PlaybackEndModes.LoopOne => "\uE8ED",
        PlaybackEndModes.Next => "\uE8EE",
        _ => "\uE768"
    };
    public string PlayModeTooltip => _playMode switch
    {
        PlaybackEndModes.LoopOne => "播放模式：单条循环（播完从头重播当前视频）· 点击切换",
        PlaybackEndModes.Next => "播放模式：顺序播放（播完自动播放下一条视频）· 点击切换",
        _ => "播放模式：播放一次（播完停止）· 点击切换"
    };

    private void CyclePlayMode()
    {
        _playMode = _playMode switch
        {
            PlaybackEndModes.Once => PlaybackEndModes.LoopOne,
            PlaybackEndModes.LoopOne => PlaybackEndModes.Next,
            _ => PlaybackEndModes.Once
        };
        OnPropertyChanged(nameof(PlayMode));
        OnPropertyChanged(nameof(PlayModeText));
        OnPropertyChanged(nameof(PlayModeGlyph));
        OnPropertyChanged(nameof(PlayModeTooltip));
        SetStatus($"播放模式：{PlayModeText}", StatusTone.Info);
        _ = SavePlayModeAsync();
    }

    private async Task SavePlayModeAsync()
    {
        try
        {
            _settings.PlaybackEndMode = _playMode;
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex) { Log.Debug(ex, "保存播放模式失败"); }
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

    /// <summary>快捷键只在粗剪工作状态下生效：没有视频 / 视频还在分析时一律不响应。</summary>
    public bool ShortcutsEnabled => _active && _current is not null && !IsLoadingVideo;

    public void HandlePlayPause() { if (CanControl) _ = TogglePlayAsync(); }
    public void HandleStep(int direction) { if (CanControl) _ = StepAsync(direction); }
    public void HandleConfirmClip() { if (ShortcutsEnabled) ConfirmClipCommand.Execute(null); }

    // ===== 绑定集合 =====
    public ObservableCollection<VideoRowViewModel> Videos { get; } = new();
    public ObservableCollection<ClipCardViewModel> Clips { get; } = new();
    public IReadOnlyList<string> SpeedLabels { get; } = new[] { "0.5×", "0.75×", "1×", "1.25×", "1.5×", "2×" };

    // ===== 当前视频 =====
    private bool _isLoadingVideo;
    public bool IsLoadingVideo
    {
        get => _isLoadingVideo;
        private set
        {
            if (!SetProperty(ref _isLoadingVideo, value)) return;
            OnPropertyChanged(nameof(CanControl));
            OnPropertyChanged(nameof(LoadingText));
            // 命令的 CanExecute 依赖 CommandManager.RequerySuggested：加载状态变化后主动刷新一次，
            // 否则「保留 / 放弃」等按钮在视频分析完成后仍保持禁用（灰色），要用户点一下界面才会恢复
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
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
    /// <summary>当前视频是否已选「保留原片段」（右下角按钮高亮）。</summary>
    public bool IsKeepOriginalSelected => _current?.IsTrimFinished == true && _current.ResultKind == VideoResultKind.FullSaved;
    /// <summary>当前视频是否已选「放弃原片段」。</summary>
    public bool IsDropOriginalSelected => _current?.IsTrimFinished == true && _current.ResultKind == VideoResultKind.Trimmed;
    public Brush OriginalSelectionBrush => _current?.IsTrimFinished == true
        ? BrushHelper.Resource("AccentHoverBrush", "#9E7DFA")
        : BrushHelper.Resource("AccentBorderBrush", "#5B4B8A");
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
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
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
        OnPropertyChanged(nameof(IsKeepOriginalSelected));
        OnPropertyChanged(nameof(IsDropOriginalSelected));
        OnPropertyChanged(nameof(OriginalSelectionBrush));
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
        _autoAdvanceTimer.Stop();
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
    public string ClipsHeaderText => $"片段（{Clips.Count}）";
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
    public RelayCommand<ClipCardViewModel> SelectClipCommand { get; }
    public AsyncRelayCommand<ClipCardViewModel> EditClipCommand { get; }
    public RelayCommand KeepOriginalCommand { get; }
    public RelayCommand DropOriginalCommand { get; }
    public RelayCommand CyclePlayModeCommand { get; }

    // ===== 生命周期 =====
    public async Task LoadAsync(ProjectState project, IReadOnlyList<VideoItem> videos, AppSettings settings)
    {
        _settings = settings;
        _project = project;
        _videos = videos.ToList();
        // 「已粗剪 / 未粗剪」按是否剪出过片段判定，与「原片段保留 / 放弃」决定相互独立
        try
        {
            var countByVideo = (await _repo.GetAllClipsAsync())
                .GroupBy(c => c.VideoId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            foreach (var video in _videos)
                video.ClipCount = countByVideo.TryGetValue(video.Id, out var n) ? n : 0;
        }
        catch (Exception ex) { Log.Warning(ex, "统计视频片段数失败"); }
        _active = true;
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        ShowToast = false;

        int speedIndex = PlaybackSpeeds.All.ToList().FindIndex(s => Math.Abs(s - settings.DefaultPlaybackSpeed) < 0.001);
        _selectedSpeedIndex = speedIndex < 0 ? 2 : speedIndex;
        OnPropertyChanged(nameof(SelectedSpeedIndex));

        _playMode = PlaybackEndModes.Normalize(settings.PlaybackEndMode);
        OnPropertyChanged(nameof(PlayMode));
        OnPropertyChanged(nameof(PlayModeText));
        OnPropertyChanged(nameof(PlayModeGlyph));
        OnPropertyChanged(nameof(PlayModeTooltip));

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
        CancelPreload();
        _pollTimer.Stop();
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
        ShowToast = false;
        _isScrubbing = false;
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

    /// <summary>关闭窗口前调用：保存粗剪进度并停止播放。</summary>
    public async Task ShutdownAsync()
    {
        _active = false;
        CancelPreload();
        _pollTimer.Stop();
        _autoAdvanceTimer.Stop();
        _toastTimer.Stop();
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
        {
            var row = new VideoRowViewModel(_videos[i], i) { ClipCount = _videos[i].ClipCount };
            Videos.Add(row);
        }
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

            // 打开视频只把待处理状态推进为处理中；绝不清除已记录的「保留 / 放弃」决定
            if (video.Status is VideoStatus.Pending or VideoStatus.CompletedWithErrors)
            {
                video.Status = VideoStatus.InProgress;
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
            video.ClipCount = _clips.Count;
            row.ClipCount = _clips.Count;
            row.Refresh();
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
                // 命中预加载缓存时直接返回，切换视频不再重新扫描整段帧表
                analysis = await AnalyzeVideoAsync(video);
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
                // 预加载阶段已经生成过波形的话，内存缓存直接命中，切换视频时立刻显示
                ImageSource? cachedWave = null;
                lock (_waveformLock) _waveformImageCache.TryGetValue(audioPath, out cachedWave);
                if (cachedWave is not null)
                {
                    WaveformImage = cachedWave;
                }
                else
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            var wave = await _waveform.GenerateWaveformAsync(audioPath);
                            if (string.IsNullOrEmpty(wave)) return;
                            var image = ImageLoader.Load(wave, 1400);
                            if (image is null) return;
                            lock (_waveformLock)
                            {
                                if (_waveformImageCache.Count >= WaveformImageCacheLimit) _waveformImageCache.Clear();
                                _waveformImageCache[audioPath] = image;
                            }
                            _ = _dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (!_active || _current is null || !string.Equals(_current.FilePath, audioPath, StringComparison.OrdinalIgnoreCase)) return;
                                WaveformImage = image;
                            }));
                        }
                        catch (Exception ex) { Log.Debug(ex, "加载音频波形失败"); }
                    });
                }
            }

            if (start > 500)
                SetStatus($"已从上次位置 {TimeFormatter.Format(start)} 继续", StatusTone.Info);
            else
                SetStatus("", StatusTone.Info);

            // 后台预加载后面最多 10 条视频的分析结果与波形，点下一条时不用再等
            SchedulePreload();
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
        PersistProgress();
        switch (_playMode)
        {
            case PlaybackEndModes.LoopOne:
                SetStatus("单条循环：从头重播", StatusTone.Info);
                ReplayCurrent();
                break;
            case PlaybackEndModes.Next:
                SetStatus("播放结束，即将播放下一条…", StatusTone.Info);
                _autoAdvanceTimer.Stop();
                _autoAdvanceTimer.Start();
                break;
            default:
                SetStatus("播放结束", StatusTone.Info);
                break;
        }
    }

    /// <summary>单条循环：播完后从头重播当前视频。</summary>
    private void ReplayCurrent()
    {
        if (!_active || _current is null || _loadError is not null) return;
        if (!_playback.HasMedia) return;
        try
        {
            _playback.SeekTo(0);
            SetCurrentTime(0);
            _playback.Play();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "循环重播失败");
        }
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
        // 用户手动播放/暂停时取消「顺序播放下一条」的等待，避免刚重播就被切走
        _autoAdvanceTimer.Stop();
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
        _autoAdvanceTimer.Stop();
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
        bool neverSetOut = !_outPointMs.HasValue;
        long? newOut = ClipRangeValidator.ResolveAutoOutPoint(_outPointMs, t, DurationMs);
        bool autoOut = neverSetOut && newOut.HasValue;
        bool clearedOut = !autoOut && newOut.HasValue && newOut.Value <= t;
        if (clearedOut) newOut = null;
        ApplyMarks(t, newOut);
        string msg = $"已设置入点 {TimeFormatter.Format(t)}";
        if (clearedOut) msg += "（原出点不晚于新入点，已一并清除）";
        if (autoOut) msg += $"（出点自动放在结尾 {TimeFormatter.Format(newOut!.Value)}） · 区间 {TimeFormatter.FormatDurationText(newOut.Value - t)} · 按 Enter 加入列表";
        else if (newOut.HasValue) msg += $" · 区间 {TimeFormatter.FormatDurationText(newOut.Value - t)} · 按 Enter 加入列表";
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
            // 这条时间线从未设过 I / O：先按 O 时入点自动放到最前面
            long? autoIn = ClipRangeValidator.ResolveAutoInPoint(null, t);
            if (!autoIn.HasValue)
            {
                SetStatus("出点必须在开头之后：请先向后定位再按 O。", StatusTone.Warning);
                return;
            }
            ApplyMarks(autoIn.Value, t);
            SetStatus($"已设置出点 {TimeFormatter.Format(t)}（入点自动放在开头 {TimeFormatter.Format(0)}）· 区间 {TimeFormatter.FormatDurationText(t)} · 按 Enter 加入列表", StatusTone.Success);
            PersistMarks();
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
        if (!EnsurePlayable()) return;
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
            // 新增片段使上一次「确认处理」的输出过期，但保留粗剪阶段选的「保留 / 放弃」决定
            video.ExportedResultKind = VideoResultKind.None;
            video.ExportedAt = null;
            video.OutputFilePath = null;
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
        video.ClipCount = _clips.Count;
        if (_currentRow is not null) { _currentRow.ClipCount = _clips.Count; _currentRow.Refresh(); }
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
        if (card is null || _current is null) return;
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
        if (card is null) return;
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
        if (_current is not null)
        {
            _current.ClipCount = _clips.Count;
            if (_currentRow is not null) { _currentRow.ClipCount = _clips.Count; _currentRow.Refresh(); }
        }
        Clips.Remove(card);
        if (!string.IsNullOrEmpty(card.Clip.ThumbnailPath))
        {
            try { if (File.Exists(card.Clip.ThumbnailPath)) File.Delete(card.Clip.ThumbnailPath); } catch { /* 忽略 */ }
        }
        if (_current is not null && _current.ExportedResultKind != VideoResultKind.None)
        {
            _current.Status = VideoStatus.InProgress;
            _current.ExportedResultKind = VideoResultKind.None;
            _current.ExportedAt = null;
            _current.OutputFilePath = null;
            _current.UpdatedAt = DateTimeOffset.Now;
            try { await _repo.UpdateVideoAsync(_current); } catch (Exception ex) { Log.Warning(ex, "重置导出结论失败"); }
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

    // ===== 原片段处理决定（只写数据库，不触碰文件夹） =====
    /// <summary>
    /// 点「保留 / 放弃」只记录当前视频的处理决定（可反复切换），不会生成、移动、重命名、删除任何文件。
    /// 真正的片段导出与原视频复制统一留到外层任务列表点「确认处理」时执行。
    /// </summary>
    private async Task SetOriginalDecisionAsync(bool keepOriginal)
    {
        var video = _current;
        if (video is null || IsLoadingVideo) return;
        if (_loadError is not null)
        {
            SetStatus("当前视频无法读取，不能设置处理决定。", StatusTone.Error);
            return;
        }

        var kind = keepOriginal ? VideoResultKind.FullSaved : VideoResultKind.Trimmed;
        bool changed = video.ResultKind != kind;
        video.ResultKind = kind;
        video.CompletedAt = DateTimeOffset.Now;
        if (changed)
        {
            // 决定变更后需要重新走「确认处理」，清除上一次决定对应的导出结论
            video.ExportedResultKind = VideoResultKind.None;
            video.ExportedAt = null;
            video.OutputFilePath = null;
            video.Status = VideoStatus.InProgress;
            video.ErrorMessage = null;
        }
        video.UpdatedAt = DateTimeOffset.Now;
        try { await _repo.UpdateVideoAsync(video); }
        catch (Exception ex) { Log.Error(ex, "保存原片段处理决定失败"); SetStatus("保存处理决定失败：" + ex.Message, StatusTone.Error); return; }

        _currentRow?.Refresh();
        RaiseCurrentVideoProps();
        await RefreshTaskStatsAsync();

        string text = keepOriginal ? "已选择：保留原片段" : "已选择：放弃原片段";
        ShowToastNow(text + "（尚未输出文件，可在任务列表点「确认处理」统一生成）", false);
        SetStatus(text + " · 已粗剪，随时可重新选择；输出留到任务列表「确认处理」统一执行。", StatusTone.Success);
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

    private VideoRowViewModel? GetNextRow()
    {
        if (_currentRow is null) return null;
        int idx = Videos.IndexOf(_currentRow);
        return idx >= 0 && idx + 1 < Videos.Count ? Videos[idx + 1] : null;
    }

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

}
