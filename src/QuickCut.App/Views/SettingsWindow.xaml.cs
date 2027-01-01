using System.Windows;
using System.Windows.Input;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly SettingsViewModel _vm;
    private bool _closing;

    public SettingsWindow(SettingsViewModel vm)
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
                _vm.CancelCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.CancelCommand.Execute(null);

    /// <summary>自动化测试用。</summary>
    public void SimulateSave() => _vm.SaveCommand.Execute(null);
    public void SimulateCancel() => _vm.CancelCommand.Execute(null);
}
