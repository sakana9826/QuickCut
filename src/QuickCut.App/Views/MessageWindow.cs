using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace QuickCut.App.Views;

/// <summary>深色风格的确认 / 提示对话框（WindowChrome 无边框，支持 Esc 取消、Enter 确认）。</summary>
public sealed class MessageWindow : Window
{
    private Button? _okButton;
    private Button? _cancelButton;

    /// <summary>自动化测试用：模拟点击“确定 / 取消”。</summary>
    public void SimulateOk() => _okButton?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    public void SimulateCancel() => _cancelButton?.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static Brush Res(string key, string fallback)
        => Application.Current?.TryFindResource(key) as Brush ?? (Brush)new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));

    private static Style? Style_(string key) => Application.Current?.TryFindResource(key) as Style;

    public MessageWindow(string title, string message, string okText, string? cancelText, bool danger,
        Action<bool>? onSuppressSessionChanged = null)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Background = Res("WindowBgBrush", "#0D0D14");
        Foreground = Res("TextPrimaryBrush", "#F5F3FA");
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        UseLayoutRounding = true;
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 44, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });

        var root = new Border
        {
            BorderBrush = Res("BorderStrongBrush", "#3B3B52"),
            BorderThickness = new Thickness(1),
            Background = Res("WindowBgBrush", "#0D0D14")
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(44) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Child = grid;

        // 标题栏
        var header = new Grid { Background = Res("SidebarBrush", "#101019") };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Res("TextPrimaryBrush", "#F5F3FA"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(18, 0, 0, 0)
        });
        var closeBtn = new Button
        {
            Content = "\uE8BB",
            Style = Style_("WindowCloseButtonStyle"),
            ToolTip = "关闭"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => { DialogResult = false; Close(); };
        Grid.SetColumn(closeBtn, 1);
        header.Children.Add(closeBtn);
        grid.Children.Add(header);

        // 正文
        var body = new TextBlock
        {
            Text = message,
            FontSize = 13.5,
            LineHeight = 22,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Res("TextPrimaryBrush", "#F5F3FA"),
            Margin = new Thickness(22, 18, 22, 6)
        };
        Grid.SetRow(body, 1);
        grid.Children.Add(body);

        // 会话级免弹勾选框（仅确认弹窗显示，提示框不显示）
        if (!string.IsNullOrEmpty(cancelText) && onSuppressSessionChanged is not null)
        {
            var suppress = new CheckBox
            {
                Content = "本次软件运行期间不再弹出确认提醒",
                Foreground = Res("TextSecondaryBrush", "#A8A8BE"),
                FontSize = 12,
                Margin = new Thickness(22, 0, 22, 2)
            };
            suppress.Checked += (_, _) => onSuppressSessionChanged(true);
            suppress.Unchecked += (_, _) => onSuppressSessionChanged(false);
            Grid.SetRow(suppress, 2);
            grid.Children.Add(suppress);
        }

        // 按钮
        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(22, 14, 22, 20)
        };
        if (!string.IsNullOrEmpty(cancelText))
        {
            var cancel = new Button
            {
                Content = cancelText,
                Style = Style_("SecondaryButtonStyle"),
                Height = 38,
                MinWidth = 96,
                IsCancel = true
            };
            cancel.Click += (_, _) => { DialogResult = false; Close(); };
            _cancelButton = cancel;
            footer.Children.Add(cancel);
        }
        var ok = new Button
        {
            Content = okText,
            Style = Style_(danger ? "DangerButtonStyle" : "PrimaryButtonStyle"),
            Height = 38,
            MinWidth = 104,
            Margin = new Thickness(string.IsNullOrEmpty(cancelText) ? 0 : 10, 0, 0, 0),
            IsDefault = true
        };
        ok.Click += (_, _) => { DialogResult = true; Close(); };
        _okButton = ok;
        footer.Children.Add(ok);
        Grid.SetRow(footer, 3);
        grid.Children.Add(footer);

        Content = root;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { DialogResult = false; Close(); e.Handled = true; }
        };
        Loaded += (_, _) =>
        {
            if (cancelText is null) ok.Focus(); else ok.Focus();
        };
    }
}
