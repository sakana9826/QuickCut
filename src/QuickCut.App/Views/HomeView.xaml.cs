using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class HomeView : UserControl
{
    private readonly DispatcherTimer _menuCloseTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };

    public HomeView()
    {
        InitializeComponent();
        _menuCloseTimer.Tick += (_, _) =>
        {
            _menuCloseTimer.Stop();
            if (DataContext is HomeViewModel vm) vm.IsNewTaskMenuOpen = false;
        };
    }

    private void OpenMenu()
    {
        _menuCloseTimer.Stop();
        if (DataContext is HomeViewModel vm) vm.IsNewTaskMenuOpen = true;
    }

    private void ScheduleMenuClose() => _menuCloseTimer.Start();

    /// <summary>点击任务卡片任意非按钮区域 → 直接进入该任务（继续处理）。</summary>
    private void TaskCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInteractiveSource(e.OriginalSource as DependencyObject)) return;
        if (sender is not FrameworkElement fe || fe.DataContext is not TaskCardViewModel card) return;
        if (DataContext is not HomeViewModel vm) return;
        if (!vm.ContinueTaskCommand.CanExecute(card)) return;
        vm.ContinueTaskCommand.Execute(card);
        e.Handled = true;
    }

    /// <summary>点击是否落在卡片内的按钮/下拉框/输入框/滚动条上（这些控件自己处理点击）。</summary>
    private static bool IsInteractiveSource(DependencyObject? source)
    {
        var current = source;
        while (current is not null)
        {
            if (current is ButtonBase || current is ComboBox || current is TextBoxBase || current is ScrollBar || current is Thumb)
                return true;
            if (current is Visual or System.Windows.Media.Media3D.Visual3D)
                current = VisualTreeHelper.GetParent(current);
            else
                current = LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void NewTaskMenu_MouseEnter(object sender, MouseEventArgs e) => OpenMenu();
    private void NewTaskMenu_MouseLeave(object sender, MouseEventArgs e) => ScheduleMenuClose();
    private void NewTaskPopup_MouseEnter(object sender, MouseEventArgs e) => OpenMenu();
    private void NewTaskPopup_MouseLeave(object sender, MouseEventArgs e) => ScheduleMenuClose();

    /// <summary>下拉菜单右边缘与「新建任务」按钮对齐，并限制在当前显示器工作区内，避免贴右边时弹出框被裁切。</summary>
    private CustomPopupPlacement[] NewTaskPopup_PlacementCallback(Size popupSize, Size targetSize, Point offset)
    {
        var wa = SystemParameters.WorkArea;
        var dpi = VisualTreeHelper.GetDpi(NewTaskButton);
        var originPx = NewTaskButton.PointToScreen(new Point(0, 0));
        // PointToScreen 返回物理像素，CustomPopupPlacement 与 WorkArea 使用 DIP，需统一到 DIP 坐标系
        var targetOrigin = new Point(originPx.X / dpi.DpiScaleX, originPx.Y / dpi.DpiScaleY);
        double screenX = targetOrigin.X + (targetSize.Width - popupSize.Width);
        if (screenX + popupSize.Width > wa.Right - 8) screenX = wa.Right - 8 - popupSize.Width;
        if (screenX < wa.Left + 8) screenX = wa.Left + 8;
        double x = screenX - targetOrigin.X;

        double y = targetSize.Height + 4;
        if (targetOrigin.Y + y + popupSize.Height > wa.Bottom - 8)
            y = Math.Max(4, targetSize.Height - popupSize.Height - 4);

        return new[] { new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Vertical) };
    }
}
