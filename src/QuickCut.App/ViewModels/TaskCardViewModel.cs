using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.App.ViewModels;

/// <summary>首页统一任务列表里的一张任务卡片（本地文件夹任务 / 在线任务）。</summary>
public sealed class TaskCardViewModel : ObservableObject
{
    private ImageSource? _cover;

    public TaskBoardItem Item { get; }

    public TaskCardViewModel(TaskBoardItem item)
    {
        Item = item;
        _cover = ImageLoader.Load(item.CoverPath, 200);
    }

    public string Id => Item.Id;
    public bool IsOnline => Item.IsOnline;
    public bool IsLegacy => Item.IsLegacy;
    public bool IsAudio => Item.MediaMode == MediaMode.Audio;
    public string Title => Item.Title;
    public string Subtitle => Item.Subtitle;
    public ProjectTaskStatus Status => Item.Status;
    public string StatusText => Item.StatusText;
    public Brush StatusBrush => BrushHelper.ForTaskStatus(Item.Status);
    public Brush StatusSoftBrush => BrushHelper.ForTaskStatusSoft(Item.Status);

    public string KindText => Item.IsOnline ? "在线任务" : (Item.IsLegacy ? "本地项目" : "本地文件夹");
    public string SourceText => Item.IsOnline ? "在线来源" : "本地来源";
    public string CountText => Item.IsOnline
        ? (Item.MediaMode == MediaMode.Audio ? "音频 1 个" : "视频 1 个")
        : $"视频 {Item.VideoTotal} 个 · 已完成 {Item.VideoDone}";
    public string ModeText => Item.MediaMode == MediaMode.Audio ? "仅音频模式" : "视频模式";
    public string PlatformText => Item.IsOnline ? OnlinePlatformExtensions.ParseKey(Item.Platform ?? "").ToDisplayName() : "";
    public string TypeBadgeText => Item.IsOnline
        ? $"{PlatformText} · {ModeText}"
        : $"{KindText} · {ModeText}";

    public double ProgressPercent => Item.ProgressPercent;
    public string ProgressText => Item.ProgressText;
    public bool ShowProgress => Item.Status is not (ProjectTaskStatus.Completed or ProjectTaskStatus.Abandoned)
                                && (Item.ProgressPercent > 0 || Item.Status is ProjectTaskStatus.Downloading or ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting);

    public string CurrentItemText => Item.CurrentItemText;
    public bool HasCurrentItem => !string.IsNullOrEmpty(Item.CurrentItemText);
    public string ClipText => Item.ClipText;
    public string LastAccessedText => "最近处理 " + Item.LastAccessedAt.LocalDateTime.ToString("MM-dd HH:mm");
    public string CreatedText => "创建于 " + Item.CreatedAt.LocalDateTime.ToString("yyyy-MM-dd HH:mm");

    public ImageSource? Cover => _cover;
    public bool HasCover => _cover is not null;
    public string CoverGlyph => Item.IsOnline ? "\uE774" : (IsAudio ? "\uE8D6" : "\uE714");

    /// <summary>后台生成封面后更新卡片预览图。</summary>
    public void SetCover(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var image = ImageLoader.Load(path, 200);
        if (image is null) return;
        _cover = image;
        OnPropertyChanged(nameof(Cover));
        OnPropertyChanged(nameof(HasCover));
    }

    public string ErrorMessage => Item.ErrorMessage ?? "";
    public bool HasError => !string.IsNullOrEmpty(Item.ErrorMessage);

    public bool IsOnlineAudio => IsOnline && IsAudio;
    public string DownloadText => IsOnline ? $"下载：{Item.DownloadStatusText ?? "—"}" : "";
    public string CutText => IsOnline ? $"粗剪：{Item.CutStatusText ?? "—"}" : "";
    public bool ShowOnlineDetail => IsOnline;

    public string ActionText => Item.ActionText;
    public bool CanConfirmProcess => Item.CanConfirmProcess && Item.Status != ProjectTaskStatus.Abandoned;
    public string ConfirmProcessText => Item.DecidedCount > 0 ? $"确认处理（{Item.DecidedCount}）" : "确认处理";
    public bool HasOutput => !string.IsNullOrWhiteSpace(Item.OutputText);
    public string OutputText => Item.OutputText;
    public bool CanAbandon => Item.CanAbandon && Item.Status != ProjectTaskStatus.Abandoned;
    public bool CanDelete => Item.Status == ProjectTaskStatus.Abandoned || Item.IsLegacy || (Item.IsOnline && Item.Status == ProjectTaskStatus.Completed);
    public bool IsAbandoned => Item.Status == ProjectTaskStatus.Abandoned;
    public string DeleteText => Item.IsLegacy ? "清除项目" : (Item.IsOnline && Item.Status == ProjectTaskStatus.Completed ? "删除记录" : "删除任务");
}
