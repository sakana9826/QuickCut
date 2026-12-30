using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using LibVLCSharp.WPF;
using QuickCut.App.ViewModels;
using QuickCut.App.Views;
using Serilog;

namespace QuickCut.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closeConfirmed;
    private AppDrawerMode _shownDrawer = AppDrawerMode.None;
    private Storyboard? _activeDrawerStoryboard;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        _vm.PropertyChanged += OnVmPropertyChanged;

        Loaded += async (_, _) =>
        {
            try { await _vm.InitializeAsync(); }
            catch (Exception ex) { Log.Error(ex, "初始化失败"); }
        };
        StateChanged += (_, _) => UpdateMaximizeGlyph();
        Closing += OnClosing;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && _vm.IsDrawerOpen)
            {
                _vm.CloseDrawerCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.DrawerMode))
            Dispatcher.BeginInvoke(new Action(UpdateDrawer));
    }

    private static T? FindVisual<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            var nested = FindVisual<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    /// <summary>
    /// LibVLC 的 VideoView 是原生子窗口（HwndHost），会始终盖在 WPF 遮罩与抽屉之上（airspace 问题）。
    /// 抽屉打开时临时隐藏其窗口、关闭时恢复，不改变播放器绑定与播放状态。
    /// </summary>
    private void SetVideoPreviewHidden(bool hidden)
    {
        try
        {
            var view = FindVisual<VideoView>(this);
            if (view is not null) view.Visibility = hidden ? Visibility.Hidden : Visibility.Visible;
        }
        catch (Exception ex) { Log.Warning(ex, "切换抽屉时调整视频预览可见性失败"); }
    }

    /// <summary>同步右侧抽屉内容；抽屉覆盖在当前页面之上，不切换 CurrentPage、不销毁页面状态。</summary>
    private void UpdateDrawer()
    {
        var mode = _vm.DrawerMode;
        if (mode == _shownDrawer) return;
        var tt = (TranslateTransform)DrawerPanel.RenderTransform;

        // 先设置“当前应停留在的位置”作为基值，再停掉上一段 HoldEnd 动画，避免停止瞬间跳变
        if (_activeDrawerStoryboard is not null)
        {
            tt.X = mode == AppDrawerMode.None ? 0 : 700;
            _activeDrawerStoryboard.Stop(this);
            _activeDrawerStoryboard = null;
        }
        _shownDrawer = mode;

        if (mode == AppDrawerMode.None)
        {
            DrawerOverlay.Visibility = Visibility.Collapsed;
            tt.X = 0;
            var outSb = ((Storyboard)FindResource("DrawerSlideOut")).Clone();
            _activeDrawerStoryboard = outSb;
            outSb.Completed += (_, _) =>
            {
                if (_vm.IsDrawerOpen) return;
                tt.X = 700;
                outSb.Stop(this);
                if (ReferenceEquals(_activeDrawerStoryboard, outSb)) _activeDrawerStoryboard = null;
                DrawerPanel.Visibility = Visibility.Collapsed;
                DrawerHost.Content = null;
                SetVideoPreviewHidden(false);
            };
            outSb.Begin(this);
            return;
        }

        SetVideoPreviewHidden(true);
        bool settings = mode == AppDrawerMode.Settings;
        DrawerGlyph.Text = settings ? "\uE713" : "\uE8EC";
        DrawerTitle.Text = settings ? "设置" : "标签管理";
        DrawerSubtitle.Text = settings
            ? "默认文件夹、扫描、播放、主题、FFmpeg 与在线视频"
            : "标签、颜色、排序与预设（修改即时生效）";
        DrawerHost.Content = settings
            ? new SettingsPanel { DataContext = _vm.SettingsDrawerViewModel }
            : new TagManagerPanel { DataContext = _vm.TagsDrawerViewModel };
        tt.X = 700;
        DrawerOverlay.Visibility = Visibility.Visible;
        DrawerPanel.Visibility = Visibility.Visible;

        var inSb = ((Storyboard)FindResource("DrawerSlideIn")).Clone();
        _activeDrawerStoryboard = inSb;
        inSb.Begin(this);
    }

    private void DrawerOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _vm.CloseDrawerCommand.Execute(null);
        e.Handled = true;
    }

    private void DrawerCloseButton_Click(object sender, RoutedEventArgs e) => _vm.CloseDrawerCommand.Execute(null);

    private void UpdateMaximizeGlyph()
    {
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = WindowState == WindowState.Maximized ? "还原" : "最大化";
    }

    private void MinButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closeConfirmed) return;
        if (_vm.Cut.IsExporting)
        {
            if (!_vm.ConfirmExitDuringExport())
            {
                e.Cancel = true;
                return;
            }
        }
        e.Cancel = true;
        _closeConfirmed = true;
        try { await _vm.Cut.ShutdownAsync(); }
        catch (Exception ex) { Log.Warning(ex, "退出前收尾失败"); }
        Close();
    }
}
