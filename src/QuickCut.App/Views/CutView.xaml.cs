using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using QuickCut.App.Services;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class CutView : UserControl
{
    private Window? _hookedWindow;
    private CutViewModel? _vm;

    public CutView()
    {
        InitializeComponent();
        // 粗剪页内不使用文本输入：禁用输入法，避免中文输入法吞掉 Space / I / O / Enter / Esc 等单键快捷键
        InputMethod.SetIsInputMethodEnabled(this, false);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += (_, _) => AttachViewModel();

        Timeline.ScrubStarted += () => Vm?.ScrubStart();
        Timeline.ScrubMoved += ms => Vm?.ScrubTo(ms);
        Timeline.ScrubCompleted += ms => Vm?.ScrubEnd(ms);
        Timeline.InDragged += ms => Vm?.DragIn(ms);
        Timeline.OutDragged += ms => Vm?.DragOut(ms);
        Timeline.MarkerDragEnded += ms => Vm?.DragEnded(ms);
        Timeline.WheelSeekRequested += steps => Vm?.RequestWheelSeek(steps);
    }

    private CutViewModel? Vm => DataContext as CutViewModel;

    /// <summary>点击音频波形：按点击位置在波形宽度中的比例定位到对应时间。</summary>
    private void Waveform_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var vm = Vm;
        if (vm is null || vm.DurationMs <= 0) return;
        if (sender is FrameworkElement fe && fe.ActualWidth > 0)
        {
            double x = e.GetPosition(fe).X;
            double fraction = Math.Clamp(x / fe.ActualWidth, 0, 1);
            long ms = (long)Math.Round(fraction * vm.DurationMs);
            vm.RequestSeek(ms);
            vm.ShowSeekStatus(ms);
        }
        e.Handled = true;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel();
        _hookedWindow = Window.GetWindow(this);
        if (_hookedWindow is not null)
        {
            _hookedWindow.PreviewKeyDown -= Window_PreviewKeyDown;
            _hookedWindow.PreviewKeyDown += Window_PreviewKeyDown;
        }
        // 播放器句柄已绑定到预览控件，通知 ViewModel 可以开始加载并播放视频了
        Vm?.NotifyViewReady();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hookedWindow is not null)
        {
            _hookedWindow.PreviewKeyDown -= Window_PreviewKeyDown;
            _hookedWindow = null;
        }
        // 视图被卸载后释放 VideoView 与播放器的绑定，避免下次进入粗剪页时 VLC 仍指向已销毁的嵌入窗口
        try
        {
            if (ReferenceEquals(Video.MediaPlayer, Vm?.Player)) Video.MediaPlayer = null;
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "解绑 VideoView 失败");
        }
        if (Vm is not null && ReferenceEquals(Vm.SetPreviewAttached, (Action<bool>)OnPreviewAttached)) Vm.SetPreviewAttached = null;
        Vm?.NotifyViewUnloaded();
    }

    /// <summary>
    /// ViewModel 在停止播放器前/重新打开视频前回调：解绑或重新绑定 LibVLC 播放器与预览 VideoView。
    /// 必须在 UI 线程执行（调用方都在 UI 线程）。
    /// </summary>
    private void OnPreviewAttached(bool attached)
    {
        if (!IsLoaded) return;
        var vm = Vm;
        var player = vm?.Player;
        if (vm is null || player is null) return;
        try
        {
            if (attached)
            {
                if (!ReferenceEquals(Video.MediaPlayer, player)) Video.MediaPlayer = player;
                bool embedded = VlcSurface.EnsureEmbedded(Video, player);
                Serilog.Log.Debug("[CutView] 重新绑定播放器到预览区：已嵌入={Embedded}，Hwnd=0x{Hwnd:X}", embedded, player.Hwnd.ToInt64());
            }
            else if (ReferenceEquals(Video.MediaPlayer, player))
            {
                Video.MediaPlayer = null;
                Serilog.Log.Debug("[CutView] 已解绑播放器与预览区（停止前）");
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "切换预览区绑定时失败");
        }
    }

    /// <summary>
    /// 把 LibVLC 播放器绑定到 VideoView，并确认 HwndHost 句柄已经交给 libvlc。
    /// </summary>
    private void AttachViewModel()
    {
        var vm = Vm;
        if (vm is null) return;
        _vm = vm;
        vm.SetPreviewAttached = OnPreviewAttached;
        if (!IsLoaded) return;
        if (!ReferenceEquals(Video.MediaPlayer, vm.Player))
        {
            try
            {
                Video.MediaPlayer = vm.Player;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "绑定 LibVLC 播放器到 VideoView 失败");
            }
        }
        bool embedded = VlcSurface.EnsureEmbedded(Video, vm.Player);
        Serilog.Log.Debug("[CutView] 预览区绑定结果：已嵌入={Embedded}，Hwnd=0x{Hwnd:X}", embedded, (vm.Player?.Hwnd ?? IntPtr.Zero).ToInt64());
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var vm = Vm;
        if (vm is null || !vm.ShortcutsEnabled) return;
        if (Keyboard.FocusedElement is TextBoxBase || Keyboard.FocusedElement is ComboBox) return;

        var key = e.Key;
        if (key == Key.System) key = e.SystemKey;
        else if (key == Key.ImeProcessed) key = e.ImeProcessedKey;
        var mods = Keyboard.Modifiers;
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) != 0) return;
        if (key is Key.Left or Key.Right or Key.Space or Key.I or Key.O)
            Serilog.Log.Debug("[CutView] 快捷键 Key={Key} Modifiers={Mods} ImeProcessed={Ime} Shift={Shift}", key, mods, e.Key == Key.ImeProcessed, IsShiftDown());

        switch (key)
        {
            case Key.Space:
                if (mods == ModifierKeys.None) { vm.HandlePlayPause(); e.Handled = true; }
                break;
            case Key.I:
                if (mods == ModifierKeys.None) { vm.SetIn(); e.Handled = true; }
                break;
            case Key.O:
                if (mods == ModifierKeys.None) { vm.SetOut(); e.Handled = true; }
                break;
            case Key.Return: // 回车（主键盘与小键盘 Enter 在 WPF 中同为 Key.Return）
                vm.HandleConfirmClip();
                e.Handled = true;
                break;
            case Key.Escape:
                vm.CancelMark();
                e.Handled = true;
                break;
            case Key.Left:
                if (IsShiftDown()) vm.RequestWheelSeek(-1);
                else vm.HandleStep(-1);
                e.Handled = true;
                break;
            case Key.Right:
                if (IsShiftDown()) vm.RequestWheelSeek(1);
                else vm.HandleStep(1);
                e.Handled = true;
                break;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>
    /// 是否按住了 Shift。除了 WPF 的 Keyboard.Modifiers，再看一次全局异步按键状态（左右 Shift 的具体键码）：
    /// 中文输入法开启时，单独的 Shift 可能被输入法吞掉，导致 WPF 拿不到 Shift 修饰键。
    /// </summary>
    private static bool IsShiftDown()
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) return true;
        return (GetAsyncKeyState(0xA0) & 0x8000) != 0 || (GetAsyncKeyState(0xA1) & 0x8000) != 0; // VK_LSHIFT / VK_RSHIFT
    }

    private void ClipCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ClipCardViewModel card)
        {
            if (Vm is { } vm && vm.EditClipCommand.CanExecute(card)) vm.EditClipCommand.Execute(card);
            e.Handled = true;
        }
    }
}
