using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using QuickCut.App.ViewModels;
using Serilog;

namespace QuickCut.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closeConfirmed;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;

        Loaded += async (_, _) =>
        {
            try { await _vm.InitializeAsync(); }
            catch (Exception ex) { Log.Error(ex, "初始化失败"); }
        };
        StateChanged += (_, _) => UpdateMaximizeGlyph();
        Closing += OnClosing;
    }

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
