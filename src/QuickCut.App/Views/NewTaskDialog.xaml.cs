using System.Windows;
using System.Windows.Input;
using QuickCut.App.ViewModels;

namespace QuickCut.App.Views;

public partial class NewTaskDialog : Window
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
                if (vm.IsStep2 && !vm.IsBusy) vm.BackCommand.Execute(null);
                else vm.CancelCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _vm.CancelCommand.Execute(null);
}
