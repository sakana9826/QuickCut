using System.IO;
using LibVLCSharp.Shared;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.App.Services;

/// <summary>
/// 对 LibVLC 播放器的封装。所有 VLC 线程回调只更新内部状态并触发事件，
/// 由 ViewModel 负责切回 UI 线程。封装了实测确认的两条 VLC 行为：
/// 1) Pause() 之后直接 Play() 不会恢复播放 —— 恢复时必须先重新定位（Time = 暂停位置）再 Play()；
/// 2) 暂停状态下 NextFrame() 画面会前进但播放器 Time 不更新 —— 逐帧后的时间由真实帧时间戳表推算。
/// </summary>
public interface IVlcPlaybackService : IDisposable
{
    LibVLC LibVlc { get; }
    MediaPlayer Player { get; }
    bool HasMedia { get; }
    bool IsPlaying { get; }
    bool IsPaused { get; }
    long CurrentTimeMs { get; }
    long DurationMs { get; }
    double Speed { get; }

    event EventHandler? StateChanged;
    event EventHandler<long>? TimeChanged;
    event EventHandler? MediaEnded;
    event EventHandler<string>? PlaybackError;

    void Open(string filePath, long startMs, double speed);
    void Play();
    void Pause();
    Task PauseAsync();
    Task StopAsync();
    void SeekTo(long ms);
    Task<long> StepFrameAsync(int direction, IReadOnlyList<long> frames, long fallbackStepMs);
    void SetSpeed(double speed);
}

public sealed class VlcPlaybackService : IVlcPlaybackService
{
    private enum PlayState { Idle, Playing, Paused, Ended }

    private static readonly object InitLock = new();
    private static bool _coreInitialized;

    private readonly object _sync = new();
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _player;
    private Media? _media;
    private PlayState _state = PlayState.Idle;
    private bool _hasMedia;
    private bool _wantPaused;
    private double _speed = 1.0;
    private long _resumeTimeMs;          // 暂停 / 逐帧 / 结束后 UI 使用的权威时间
    private long _knownDurationMs;
    private long? _pendingSeekMs;        // 下次 Playing 事件后要执行的定位
    private long _pendingEchoMs = -1;    // 主动 seek 后播放器尚未追上时对外报告的目标时间
    private long _pendingEchoUntilTick;
    private int? _stepIndex;             // 逐帧会话中的帧索引
    private bool _disposed;
    private bool _stopping;              // StopAsync 正在等待启动完成后停止
    private TaskCompletionSource<bool>? _playingStarted; // 本轮 Play/Open 后是否已收到真正的 Playing 事件

    public LibVLC LibVlc => _libVlc;
    public MediaPlayer Player => _player;
    public double Speed { get { lock (_sync) return _speed; } }

    public event EventHandler? StateChanged;
    public event EventHandler<long>? TimeChanged;
    public event EventHandler? MediaEnded;
    public event EventHandler<string>? PlaybackError;

    public VlcPlaybackService()
    {
        if (!_coreInitialized)
        {
            lock (InitLock)
            {
                if (!_coreInitialized)
                {
                    LibVLCSharp.Shared.Core.Initialize();
                    _coreInitialized = true;
                }
            }
        }

        _libVlc = new LibVLC("--no-video-title-show", "--quiet", "--no-snapshot-preview", "--no-osd");
        VlcLogBridge.Attach(_libVlc, "main");
        _player = new MediaPlayer(_libVlc) { EnableHardwareDecoding = true, EnableKeyInput = false, EnableMouseInput = false };
        _player.Playing += OnPlaying;
        _player.EndReached += OnEndReached;
        _player.EncounteredError += OnEncounteredError;
        _player.LengthChanged += OnLengthChanged;
    }

    public bool HasMedia { get { lock (_sync) return _hasMedia; } }
    public bool IsPlaying { get { lock (_sync) return _state == PlayState.Playing; } }
    public bool IsPaused { get { lock (_sync) return _state == PlayState.Paused; } }

    public long DurationMs
    {
        get
        {
            long len = _player.Length;
            long known;
            lock (_sync) known = _knownDurationMs;
            long v = len > 0 ? len : known;
            return v > 0 ? v : 0;
        }
    }

    public long CurrentTimeMs
    {
        get
        {
            PlayState state;
            long resume, echoTarget, echoUntil;
            lock (_sync)
            {
                state = _state;
                resume = _resumeTimeMs;
                echoTarget = _pendingEchoMs;
                echoUntil = _pendingEchoUntilTick;
            }
            if (state != PlayState.Playing) return resume;

            long raw = _player.Time;
            if (echoTarget >= 0)
            {
                if (raw >= 0 && Math.Abs(raw - echoTarget) <= 800)
                {
                    lock (_sync) _pendingEchoMs = -1;
                    return raw;
                }
                if (Environment.TickCount64 <= echoUntil) return echoTarget;
                lock (_sync) _pendingEchoMs = -1;
            }
            return Math.Max(0, raw);
        }
    }

    public void Open(string filePath, long startMs, double speed)
    {
        ThrowIfDisposed();
        Media? old;
        lock (_sync)
        {
            old = _media;
            _media = null;
        }
        _player.Stop();
        old?.Dispose();

        var media = new Media(_libVlc, new Uri(Path.GetFullPath(filePath)));
        lock (_sync)
        {
            _media = media;
            _hasMedia = true;
            _speed = speed <= 0 ? 1.0 : speed;
            _resumeTimeMs = Math.Max(0, startMs);
            _knownDurationMs = 0;
            _stepIndex = null;
            _pendingEchoMs = -1;
            _pendingSeekMs = _resumeTimeMs > 250 ? _resumeTimeMs : null;
            _wantPaused = false;
            _state = PlayState.Playing; // 期望状态：Playing 事件到达后正式确认
            _playingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _player.Play(media);
        RaiseState();
    }

    public void Play()
    {
        ThrowIfDisposed();
        PlayState state;
        long resume;
        lock (_sync)
        {
            state = _state;
            resume = _resumeTimeMs;
            _wantPaused = false;
            _stepIndex = null;
        }

        switch (state)
        {
            case PlayState.Playing:
                return;
            case PlayState.Paused:
                // 实测：Pause() 后直接 Play() 不会恢复，必须先在暂停态重新定位再 Play()
                _player.Time = resume;
                try { _player.SetRate((float)Speed); } catch { /* 忽略 */ }
                lock (_sync)
                {
                    _pendingEchoMs = resume;
                    _pendingEchoUntilTick = Environment.TickCount64 + 700;
                    _state = PlayState.Playing;
                    _playingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                _player.Play();
                RaiseState();
                RaiseTime(resume);
                return;
            default:
                // Idle（未开始）或 Ended（播完后重播）
                Media? media;
                lock (_sync)
                {
                    media = _media;
                    if (!_hasMedia || media is null) return;
                    if (state == PlayState.Ended && _resumeTimeMs >= _knownDurationMs && _knownDurationMs > 0)
                        _resumeTimeMs = 0;
                    _pendingSeekMs = _resumeTimeMs > 250 ? _resumeTimeMs : null;
                    _pendingEchoMs = -1;
                    _state = PlayState.Playing;
                    _playingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
                if (state == PlayState.Ended) _player.Stop();
                _player.Play(media);
                RaiseState();
                return;
        }
    }

    public void Pause()
    {
        ThrowIfDisposed();
        lock (_sync)
        {
            if (_state != PlayState.Playing) return;
            _wantPaused = true;
        }
        long t = CurrentTimeMs;
        lock (_sync)
        {
            _resumeTimeMs = t;
            _stepIndex = null;
            _pendingEchoMs = -1;
            _state = PlayState.Paused;
        }
        _player.Pause();
        RaiseState();
        RaiseTime(t);
    }

    public async Task PauseAsync()
    {
        if (!IsPlaying) return;
        Pause();
        // 等待 VLC 真正进入 Paused（最多约 600ms），否则随后的逐帧/定位不可靠
        for (int i = 0; i < 30; i++)
        {
            var s = _player.State;
            if (s == VLCState.Paused || s == VLCState.Stopped || s == VLCState.Ended || s == VLCState.NothingSpecial) break;
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// 停止播放并释放当前媒体。libvlc 的 stop 会等视频输出线程退出，而 vout 线程可能正在同步等待 UI 线程消息，
    /// 在 UI 线程同步调用会互锁卡死整个界面（实测：在粗剪页播放中直接停用会卡死）。
    /// 因此从 UI 线程调用时把真正的 stop 放到后台线程执行并 await，让 UI 线程继续泵消息直到完成。
    /// </summary>
    public async Task StopAsync()
    {
        if (_disposed) return;

        // libvlc 3.x 的原生 stop 会等输入线程收尾；如果此时播放器还处在“刚调用 Play、媒体尚未打开完成（vout 未就绪）”的启动阶段，
        // 原生层会互锁卡死（实测：进入粗剪页约 0.6 秒内立刻停用/切视频，Stop 永不返回）。
        // 所以先等本轮真正的 Playing 事件到达（最多 2 秒）再停；等待期间界面照常响应，状态标记为“停止中”。
        Task? waitPlaying = null;
        lock (_sync)
        {
            _stopping = true;
            if (_playingStarted is { } tcs && !tcs.Task.IsCompleted) waitPlaying = tcs.Task;
        }
        if (waitPlaying is not null)
        {
            await Task.WhenAny(waitPlaying, Task.Delay(2000)).ConfigureAwait(true);
            await Task.Delay(80).ConfigureAwait(true);
        }

        Media? old;
        lock (_sync)
        {
            _stopping = false;
            _wantPaused = false;
            _state = PlayState.Idle;
            _hasMedia = false;
            _resumeTimeMs = 0;
            _knownDurationMs = 0;
            _stepIndex = null;
            _pendingSeekMs = null;
            _pendingEchoMs = -1;
            _playingStarted = null;
            old = _media;
            _media = null;
        }

        // 即便规范做法是等 Playing 事件，libvlc 的 stop 仍可能耗时较久，因此放到后台线程执行，避免阻塞 UI 线程
        if (SynchronizationContext.Current is not null)
            await Task.Run(StopNative).ConfigureAwait(true);
        else
            StopNative();

        old?.Dispose();
        RaiseState();
    }

    private void StopNative()
    {
        long t0 = Environment.TickCount64;
        Log.Debug("[VLC] StopNative 进入，线程={Thread}，状态={State}", Environment.CurrentManagedThreadId, _player.State);
        try { _player.Stop(); } catch (Exception ex) { Log.Debug(ex, "VLC Stop 异常"); }
        long dt = Environment.TickCount64 - t0;
        Log.Debug("[VLC] StopNative 退出，用时 {Ms} ms，状态={State}", dt, _player.State);
    }

    public void SeekTo(long ms)
    {
        ThrowIfDisposed();
        PlayState state;
        long duration;
        lock (_sync)
        {
            if (!_hasMedia) return;
            state = _state;
            duration = _knownDurationMs;
        }
        long len = _player.Length;
        if (len > 0) duration = len;
        long target = Math.Clamp(ms, 0, duration > 0 ? duration : Math.Max(0, ms));

        if (state == PlayState.Playing)
        {
            lock (_sync)
            {
                _resumeTimeMs = target;
                _stepIndex = null;
                _pendingEchoMs = target;
                _pendingEchoUntilTick = Environment.TickCount64 + 700;
            }
            _player.Time = target;
            RaiseTime(target);
            return;
        }

        if (state == PlayState.Paused)
        {
            lock (_sync)
            {
                _resumeTimeMs = target;
                _stepIndex = null;
            }
            _player.Time = target; // 暂停态定位：VLC 保持 Paused，画面更新到目标位置
            RaiseTime(target);
            return;
        }

        if (state == PlayState.Ended)
        {
            // 播放结束后点击时间轴：从目标位置重新开始播放
            Media? media;
            lock (_sync)
            {
                media = _media;
                _resumeTimeMs = target;
                _pendingSeekMs = target > 250 ? target : null;
                _pendingEchoMs = target;
                _pendingEchoUntilTick = Environment.TickCount64 + 700;
                _stepIndex = null;
                _state = PlayState.Playing;
            }
            if (media is not null)
            {
                _player.Stop();
                _player.Play(media);
                RaiseState();
                RaiseTime(target);
            }
            return;
        }

        // Idle
        lock (_sync) _resumeTimeMs = target;
        RaiseTime(target);
    }

    public async Task<long> StepFrameAsync(int direction, IReadOnlyList<long> frames, long fallbackStepMs)
    {
        ThrowIfDisposed();
        if (!HasMedia) return 0;
        {
            PlayState state;
            lock (_sync) state = _state;
            if (state == PlayState.Ended) return CurrentTimeMs;
            if (state == PlayState.Playing) await PauseAsync();
        }

        long resume, duration;
        lock (_sync)
        {
            if (_state != PlayState.Paused) return _resumeTimeMs;
            resume = _resumeTimeMs;
            duration = _knownDurationMs;
        }
        if (duration <= 0) duration = DurationMs;

        long step = fallbackStepMs > 0 ? fallbackStepMs : 40;

        if (frames.Count >= 2)
        {
            int cur;
            lock (_sync)
            {
                if (_stepIndex.HasValue) cur = Math.Clamp(_stepIndex.Value, 0, frames.Count - 1);
                else
                {
                    cur = FrameTimeline.IndexAtOrBefore(frames, resume);
                    if (cur < 0) cur = 0;
                }
            }
            int next = Math.Clamp(cur + direction, 0, frames.Count - 1);
            if (next == cur)
            {
                lock (_sync) _stepIndex = cur;
                RaiseTime(resume);
                return resume;
            }

            long newTime = frames[next];
            if (direction > 0)
            {
                _player.NextFrame();
            }
            else
            {
                // VLC 没有“上一帧”：定位到上一帧的显示区间内（该帧时间戳与下一帧时间戳的中点前）
                long start = frames[next];
                long end = next + 1 < frames.Count ? frames[next + 1] : start + step;
                long target = start + Math.Max(1, (end - start) / 2);
                _player.Time = target;
            }
            lock (_sync)
            {
                _stepIndex = next;
                _resumeTimeMs = newTime;
            }
            RaiseTime(newTime);
            return newTime;
        }

        // 没有帧时间戳表（分析失败等）时的兜底：按平均帧间隔估算
        long fallbackTarget = Math.Clamp(resume + direction * step, 0, Math.Max(0, duration));
        if (direction > 0)
        {
            _player.NextFrame();
            fallbackTarget = Math.Clamp(resume + step, 0, Math.Max(0, duration));
        }
        else
        {
            _player.Time = fallbackTarget;
        }
        lock (_sync)
        {
            _stepIndex = null;
            _resumeTimeMs = fallbackTarget;
        }
        RaiseTime(fallbackTarget);
        return fallbackTarget;
    }

    public void SetSpeed(double speed)
    {
        if (speed <= 0) speed = 1.0;
        lock (_sync) _speed = speed;
        try { _player.SetRate((float)speed); } catch (Exception ex) { Log.Debug(ex, "VLC SetRate 异常"); }
    }

    // ===== VLC 线程回调 =====

    private void OnPlaying(object? sender, EventArgs e)
    {
        long? seek = null;
        bool pauseNow;
        double speed;
        lock (_sync)
        {
            _playingStarted?.TrySetResult(true);
            if (_stopping) return; // 正在等待启动完成后停止：只负责通知“已真正开始播放”，不再改动状态
            if (_pendingSeekMs.HasValue)
            {
                seek = _pendingSeekMs;
                _pendingSeekMs = null;
            }
            pauseNow = _wantPaused;
            speed = _speed;
        }

        try { _player.SetRate((float)speed); } catch { /* 忽略 */ }
        if (seek.HasValue && seek.Value > 0)
        {
            lock (_sync)
            {
                _pendingEchoMs = seek.Value;
                _pendingEchoUntilTick = Environment.TickCount64 + 700;
            }
            // 不能在 VLC 事件线程里同步设置 Time：libvlc 会等这次回调返回才继续初始化 vout，
            // 结果续播卡在起点（画面黑、时间不走），随后 stop 还会在原生层互锁（实测卡死）。改为投递到后台线程执行。
            long target = seek.Value;
            _ = Task.Run(() =>
            {
                try { _player.Time = target; }
                catch (Exception ex) { Log.Debug(ex, "续播定位失败：{Target} ms", target); }
            });
        }

        if (pauseNow)
        {
            long t;
            lock (_sync)
            {
                t = _pendingSeekMs ?? _resumeTimeMs;
                _resumeTimeMs = t;
                _state = PlayState.Paused;
            }
            try { _player.Pause(); } catch { /* 忽略 */ }
            RaiseState();
            RaiseTime(t);
            return;
        }

        lock (_sync)
        {
            if (_state == PlayState.Paused) return; // 已被用户暂停，不要覆盖状态
            _state = PlayState.Playing;
        }
        RaiseState();
    }

    private void OnEndReached(object? sender, EventArgs e)
    {
        long t;
        lock (_sync)
        {
            _playingStarted?.TrySetResult(true);
            _state = PlayState.Ended;
            _wantPaused = false;
            _stepIndex = null;
            _pendingEchoMs = -1;
            t = _knownDurationMs > 0 ? _knownDurationMs : Math.Max(0, _player.Time);
            _resumeTimeMs = t;
        }
        RaiseState();
        RaiseTime(t);
        try { MediaEnded?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { Log.Warning(ex, "MediaEnded 处理异常"); }
    }

    private void OnEncounteredError(object? sender, EventArgs e)
    {
        lock (_sync)
        {
            _playingStarted?.TrySetResult(false);
            _state = PlayState.Idle;
            _pendingSeekMs = null;
        }
        RaiseState();
        try { PlaybackError?.Invoke(this, "播放器无法解码或打开该视频，请确认文件未损坏。"); } catch { /* 忽略 */ }
    }

    private void OnLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        if (e.Length <= 0) return;
        lock (_sync) _knownDurationMs = e.Length;
    }

    private void RaiseState()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); } catch (Exception ex) { Log.Warning(ex, "StateChanged 处理异常"); }
    }

    private void RaiseTime(long ms)
    {
        try { TimeChanged?.Invoke(this, ms); } catch (Exception ex) { Log.Warning(ex, "TimeChanged 处理异常"); }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(VlcPlaybackService));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Log.Debug("[VLC] Dispose 开始");
        try
        {
            _player.Playing -= OnPlaying;
            _player.EndReached -= OnEndReached;
            _player.EncounteredError -= OnEncounteredError;
            _player.LengthChanged -= OnLengthChanged;
            _player.Stop();
        }
        catch { /* 忽略 */ }
        Log.Debug("[VLC] Dispose Stop 完成");
        try { _media?.Dispose(); } catch { /* 忽略 */ }
        try { _player.Dispose(); } catch { /* 忽略 */ }
        try { _libVlc.Dispose(); } catch { /* 忽略 */ }
        Log.Debug("[VLC] Dispose 完成");
    }
}
