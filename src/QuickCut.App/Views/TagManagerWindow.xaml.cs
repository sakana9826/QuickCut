using System.Windows;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class TagManagerWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly TagManagerViewModel _vm;
    private bool _closing;

    public TagManagerWindow(TagManagerViewModel vm)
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
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.CloseCommand.Execute(null);

    /// <summary>自动化测试用。</summary>
    public void SimulateClose() => _vm.CloseCommand.Execute(null);
}
