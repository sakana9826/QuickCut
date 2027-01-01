using System.IO;
using System.Windows;
using Microsoft.Win32;
using QuickCut.App.ViewModels;
using QuickCut.App.Views;
using Serilog;

namespace QuickCut.App.Services;

public interface IDialogService
{
    bool Confirm(string title, string message, string okText = "确定", string cancelText = "取消", bool danger = false);
    void Info(string title, string message);
    string? PickFolder(string title, string? initialDirectory);
    string? PickFile(string title, string filter, string? initialDirectory);
    bool ShowClipConfirm(ClipConfirmViewModel vm);
    bool ShowNewTask(NewTaskDialogViewModel vm);
    bool ShowTagManager(TagManagerViewModel vm);
    bool ShowSettings(SettingsViewModel vm);
}

public sealed class DialogService : IDialogService
{
    /// <summary>自动化场景可注入文件夹选择结果（参数为 title, initialDirectory；返回 null 表示取消）。</summary>
    public static Func<string?, string?, string?>? FolderPickerOverride { get; set; }

    private static Window? Owner
    {
        get
        {
            var w = Application.Current?.MainWindow;
            return w is { IsLoaded: true } ? w : null;
        }
    }

    public bool Confirm(string title, string message, string okText = "确定", string cancelText = "取消", bool danger = false)
    {
        if (ConfirmPolicy.IsSuppressed) return true;
        var w = new MessageWindow(title, message, okText, cancelText, danger,
            suppressed => ConfirmPolicy.SuppressForSession = suppressed);
        if (Owner is not null) w.Owner = Owner;
        return w.ShowDialog() == true;
    }

    public void Info(string title, string message)
    {
        var w = new MessageWindow(title, message, "知道了", null, false);
        if (Owner is not null) w.Owner = Owner;
        w.ShowDialog();
    }

    public string? PickFolder(string title, string? initialDirectory)
    {
        if (FolderPickerOverride is not null) return FolderPickerOverride(title, initialDirectory);
        try
        {
            var dlg = new OpenFolderDialog { Title = title, Multiselect = false };
            var init = (initialDirectory ?? "").Trim().Trim('"');
            if (init.Length > 0)
            {
                try
                {
                    if (Directory.Exists(init)) dlg.InitialDirectory = init;
                    else
                    {
                        var parent = Path.GetDirectoryName(init);
                        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) dlg.InitialDirectory = parent;
                    }
                }
                catch { /* 忽略无效初始目录 */ }
            }
            bool? ok = Owner is not null ? dlg.ShowDialog(Owner) : dlg.ShowDialog();
            return ok == true ? dlg.FolderName : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "选择文件夹失败");
            return null;
        }
    }

    public string? PickFile(string title, string filter, string? initialDirectory)
    {
        try
        {
            var dlg = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true, Multiselect = false };
            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                dlg.InitialDirectory = initialDirectory;
            bool? ok = Owner is not null ? dlg.ShowDialog(Owner) : dlg.ShowDialog();
            return ok == true ? dlg.FileName : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "选择文件失败");
            return null;
        }
    }

    public bool ShowClipConfirm(ClipConfirmViewModel vm)
    {
        var w = new ClipConfirmWindow(vm);
        if (Owner is not null) w.Owner = Owner;
        return w.ShowDialog() == true;
    }

    public bool ShowNewTask(NewTaskDialogViewModel vm)
    {
        var w = new NewTaskDialog(vm);
        if (Owner is not null) w.Owner = Owner;
        return w.ShowDialog() == true;
    }

    public bool ShowTagManager(TagManagerViewModel vm)
    {
        var w = new TagManagerWindow(vm);
        if (Owner is not null) w.Owner = Owner;
        return w.ShowDialog() == true;
    }

    public bool ShowSettings(SettingsViewModel vm)
    {
        var w = new SettingsWindow(vm);
        if (Owner is not null) w.Owner = Owner;
        return w.ShowDialog() == true;
    }
}
