using System.Windows;
using System.Windows.Input;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class NewTaskDialog : Wpf.Ui.Controls.FluentWindow
{
    private readonly NewTaskDialogViewModel _vm;
    private bool _closing;

    public NewTaskDialog(NewTaskDialogViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        vm.CloseRequested += ok =>
        {
            if (_closing) return;
            _closing = true;
            try { DialogResult = ok; } catch { Close(); }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                if (!vm.IsBusy) vm.CancelCommand.Execute(null);
                e.Handled = true;
            }
        };
        // 标题栏关闭按钮 / Alt+F4 与「取消」走同一条路径，避免绕过 ViewModel 的收尾逻辑
        Closing += (_, e) =>
        {
            if (_closing) return;
            e.Cancel = true;
            if (!vm.IsBusy) vm.CancelCommand.Execute(null);
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.CancelCommand.Execute(null);
}
