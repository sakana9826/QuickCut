using System.IO;
using System.Windows;
using System.Windows.Input;
using LibVLCSharp.Shared;
using QuickCut.App.ViewModels;
using Serilog;

namespace QuickCut.App.Views;

public partial class ClipConfirmWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly ClipConfirmViewModel _vm;
    private LibVLC? _libVlc;
    private MediaPlayer? _player;
    private Media? _media;
    private bool _previewPlaying;
    private bool _pendingStart;
    private long _resumeMs;
    private bool _closing;

    public ClipConfirmWindow(ClipConfirmViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.CloseRequested += OnCloseRequested;
        Loaded += (_, _) => StartPreview();
        Closed += (_, _) => StopPreview();
        Closing += (_, e) =>
        {
            if (_closing) return;
            // Alt+F4 等直接关窗：取消这次关闭，改走“先释放预览再关窗”的安全流程（等同取消）
            e.Cancel = true;
            vm.CancelCommand.Execute(null);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (_vm.IsAddingTag)
            {
                if (e.Key == Key.Escape) { _vm.CancelAddTagCommand.Execute(null); e.Handled = true; }
                else if (e.Key == Key.Return) { _vm.ConfirmAddTagCommand.Execute(null); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Escape)
            {
                _vm.CancelCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    private void AddTagButton_Click(object sender, RoutedEventArgs e)
    {
        _vm.StartAddTagCommand.Execute(null);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { NewTagBox.Focus(); Keyboard.Focus(NewTagBox); } catch { /* 忽略 */ }
        }), System.Windows.Threading.DispatcherPriority.Input);
    }

    private void NewTagBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (NewTagBox.Visibility == Visibility.Visible)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try { NewTagBox.Focus(); NewTagBox.SelectAll(); } catch { /* 忽略 */ }
            }), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void OnCloseRequested(bool confirmed)
    {
        if (_closing) return;
        _closing = true;
        Log.Debug("[ClipConfirm] 关闭确认窗，先释放预览");
        var release = StopPreview();
        FinishCloseAsync(confirmed, release);
    }

    /// <summary>
    /// 等预览播放器在后台彻底停止（VLC 自己销毁视频子窗口）后，再设置 DialogResult 关闭对话框。
    /// 若先销毁窗口，嵌入的视频窗口会连同宿主一起被拆掉，与 VLC 的收尾线程互锁，导致关闭时界面卡死。
    /// </summary>
    private async void FinishCloseAsync(bool confirmed, Task? release)
    {
        try
        {
            if (release is not null) await release.ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[ClipConfirm] 等待预览释放异常");
        }
        try
        {
            DialogResult = confirmed;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "[ClipConfirm] 设置 DialogResult 失败，改用 Close");
            try { Close(); } catch { /* 忽略 */ }
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.CancelCommand.Execute(null);

    /// <summary>自动化测试用：相当于点击“确认添加片段” / “取消”。</summary>
    public void SimulateConfirm() => _vm.ConfirmCommand.Execute(null);
    public void SimulateCancel() => _vm.CancelCommand.Execute(null);

    private void PreviewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_player is null || _media is null || _libVlc is null)
        {
            StartPreview();
            return;
        }
        if (_previewPlaying)
        {
            _previewPlaying = false;
            try { _player.Pause(); } catch { /* 忽略 */ }
            _resumeMs = _player.Time;
            UpdatePreviewButton();
        }
        else
        {
            _previewPlaying = true;
            try
            {
                // 实测：Pause() 后必须先在暂停态定位再 Play() 才能恢复
                _player.Time = _resumeMs;
                _player.Play();
            }
            catch (Exception ex) { Log.Debug(ex, "预览恢复失败"); }
            UpdatePreviewButton();
        }
    }

    private void StartPreview()
    {
        if (_player is not null || string.IsNullOrWhiteSpace(_vm.PreviewPath) || !File.Exists(_vm.PreviewPath)) return;
        try
        {
            _libVlc = new LibVLC("--no-video-title-show", "--quiet", "--no-osd", "--no-snapshot-preview");
            QuickCut.App.Services.VlcLogBridge.Attach(_libVlc, "preview");
            _player = new MediaPlayer(_libVlc) { EnableHardwareDecoding = true, EnableKeyInput = false, EnableMouseInput = false };
            PreviewVideo.MediaPlayer = _player;
            // 必须在 Play 之前让 libvlc 拿到嵌入窗口句柄，否则预览会在屏幕左上角弹出独立窗口
            bool embedded = QuickCut.App.Services.VlcSurface.EnsureEmbedded(PreviewVideo, _player);
            Log.Debug("[ClipConfirm] 预览区嵌入={Embedded}，Hwnd=0x{Hwnd:X}", embedded, _player.Hwnd.ToInt64());
            _media = new Media(_libVlc, new Uri(Path.GetFullPath(_vm.PreviewPath)));

            _player.Playing += (_, _) =>
            {
                if (!_pendingStart) return;
                _pendingStart = false;
                // 注意：不能在 VLC 的事件线程里直接 seek（实测会把 vout 初始化拖死，预览一片黑），
                // 投递到 UI 线程再定位到片段起点。
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_previewPlaying || _closing || _player is null) return;
                    try { _player.Time = _vm.PreviewStartMs; } catch (Exception ex) { Log.Debug(ex, "预览定位起点失败"); }
                }));
            };
            _player.TimeChanged += (_, e) =>
            {
                if (!_previewPlaying) return;
                long start = _vm.PreviewStartMs, end = _vm.PreviewEndMs;
                long t = e.Time;
                if (t >= end - 30 || t < start - 500)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_previewPlaying || _closing || _player is null) return;
                        try { _player.Time = start; } catch { /* 忽略 */ }
                    }));
                }
            };
            _player.EndReached += (_, _) =>
            {
                if (!_previewPlaying || _closing) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_previewPlaying || _closing || _player is null || _media is null) return;
                    try
                    {
                        _pendingStart = true;
                        _player.Stop();
                        _player.Play(_media);
                    }
                    catch (Exception ex) { Log.Debug(ex, "预览循环重播失败"); }
                }));
            };
            _player.EncounteredError += (_, _) =>
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _previewPlaying = false;
                    PreviewStatusText.Text = "该视频无法在预览窗口中播放（不影响确认与导出）";
                    UpdatePreviewButton();
                }));
            };

            _pendingStart = true;
            _previewPlaying = true;
            _player.Play(_media);
            UpdatePreviewButton();
            PreviewStatusText.Text = "";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "片段预览初始化失败");
            PreviewStatusText.Text = "预览不可用：" + ex.Message + "（不影响确认与导出）";
            _previewPlaying = false;
            UpdatePreviewButton();
        }
    }

    private void UpdatePreviewButton()
    {
        if (PreviewToggleGlyph is null || PreviewToggleText is null) return;
        PreviewToggleGlyph.Text = _previewPlaying ? "\uE769" : "\uE768";
        PreviewToggleText.Text = _previewPlaying ? "暂停预览" : "播放预览";
    }

    private Task? StopPreview()
    {
        _previewPlaying = false;
        var player = _player;
        var media = _media;
        var libvlc = _libVlc;
        _player = null;
        _media = null;
        _libVlc = null;

        // 先在 UI 线程把播放器从 VideoView 上解绑（这一步不涉及阻塞等待）
        try { PreviewVideo.MediaPlayer = null; } catch (Exception ex) { Log.Debug(ex, "[ClipConfirm] 预览解绑异常"); }
        if (player is null && media is null && libvlc is null) return null;

        // 停止与释放放到后台线程：对挂着 VideoView 的播放器做 Stop/Dispose 可能等待渲染线程收尾，
        // 放在 UI 线程上会把关闭窗口和整个界面卡住。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        return Task.Run(() =>
        {
            try { player?.Stop(); } catch (Exception ex) { Log.Debug(ex, "[ClipConfirm] 预览 Stop 异常"); }
            try { media?.Dispose(); } catch { /* 忽略 */ }
            try { player?.Dispose(); } catch { /* 忽略 */ }
            try { libvlc?.Dispose(); } catch { /* 忽略 */ }
            Log.Debug("[ClipConfirm] 预览播放器已在后台释放，用时 {Ms} ms", sw.ElapsedMilliseconds);
        });
    }
}
