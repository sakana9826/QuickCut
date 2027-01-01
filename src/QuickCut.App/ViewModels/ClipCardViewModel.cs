using System.Collections.ObjectModel;
using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

/// <summary>右侧“待导出片段”列表里的一张卡片。</summary>
public sealed class ClipCardViewModel : ObservableObject
{
    private ImageSource? _thumbnail;

    public ClipItem Clip { get; }

    public ClipCardViewModel(ClipItem clip)
    {
        Clip = clip;
        _thumbnail = ImageLoader.Load(clip.ThumbnailPath, 240);
        Tags = new ObservableCollection<TagBadge>(clip.Tags.Select(t => new TagBadge(t.Name, t.ColorHex)));
    }

    public string Id => Clip.Id;
    public int Number => Clip.Number;
    public string NumberText => $"#{Clip.Number:000}";
    public string FileName => Clip.FileName;
    public string StartText => TimeFormatter.Format(Clip.StartMs);
    public string EndText => TimeFormatter.Format(Clip.EndMs);
    public string DurationText => TimeFormatter.FormatDurationText(Clip.DurationMs);
    public string RangeText => $"{TimeFormatter.FormatCompact(Clip.StartMs)} → {TimeFormatter.FormatCompact(Clip.EndMs)} · {DurationText}";

    public ImageSource? Thumbnail => _thumbnail;
    public bool HasThumbnail => _thumbnail is not null;
    public ObservableCollection<TagBadge> Tags { get; }
    public bool HasTags => Tags.Count > 0;

    public ClipExportStatus Status => Clip.ExportStatus;
    public string StatusText => Clip.ExportStatus.ToDisplayText();
    public Brush StatusBrush => BrushHelper.ForClipStatus(Clip.ExportStatus);
    public Brush StatusSoftBrush => BrushHelper.ForClipStatusSoft(Clip.ExportStatus);
    public bool IsExported => Clip.ExportStatus == ClipExportStatus.Exported;
    public bool CanRetry => Clip.ExportStatus is ClipExportStatus.Failed or ClipExportStatus.Cancelled;
    public bool HasError => CanRetry && !string.IsNullOrWhiteSpace(Clip.ExportError);
    public string ErrorText => Clip.ExportError ?? "";

    public bool IsKeyframeSnapped => Clip.IsKeyframeSnapped;
    public string KeyframeNote => Clip.IsKeyframeSnapped
        ? $"流复制实际范围 {TimeFormatter.FormatCompact(Clip.ActualStartMs)} → {TimeFormatter.FormatCompact(Clip.ActualEndMs)}（{TimeFormatter.FormatDurationText(Clip.ActualDurationMs)}）"
        : "";
    public string ExportedPath => Clip.ExportedPath ?? "";
    public string ExportedAtText => Clip.ExportedAt.HasValue ? $"导出于 {Clip.ExportedAt.Value:HH:mm:ss}" : "";

    public void RefreshAll()
    {
        _thumbnail = ImageLoader.Load(Clip.ThumbnailPath, 240);
        OnPropertyChanged(nameof(Thumbnail));
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(StatusSoftBrush));
        OnPropertyChanged(nameof(IsExported));
        OnPropertyChanged(nameof(CanRetry));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(IsKeyframeSnapped));
        OnPropertyChanged(nameof(KeyframeNote));
        OnPropertyChanged(nameof(ExportedPath));
        OnPropertyChanged(nameof(ExportedAtText));
        OnPropertyChanged(nameof(RangeText));
        Tags.Clear();
        foreach (var t in Clip.Tags) Tags.Add(new TagBadge(t.Name, t.ColorHex));
        OnPropertyChanged(nameof(HasTags));
    }
}

/// <summary>导出结果面板里的一条未成功记录。</summary>
public sealed class ExportFailureViewModel
{
    public ClipItem Clip { get; }
    public ExportFailureViewModel(ClipItem clip) => Clip = clip;
    public string NumberText => $"#{Clip.Number:000}";
    public string FileName => Clip.FileName;
    public string StatusText => Clip.ExportStatus.ToDisplayText();
    public string ErrorText => string.IsNullOrWhiteSpace(Clip.ExportError)
        ? (Clip.ExportStatus == ClipExportStatus.Cancelled ? "已取消导出" : "尚未导出成功")
        : Clip.ExportError!;
}

/// <summary>左侧视频列表中的一行。</summary>
public sealed class VideoRowViewModel : ObservableObject
{
    private bool _isCurrent;
    private int _clipCount;

    public VideoItem Video { get; }
    public int IndexZeroBased { get; }

    public VideoRowViewModel(VideoItem video, int index)
    {
        Video = video;
        IndexZeroBased = index;
    }

    public string Id => Video.Id;
    public string IndexText => (IndexZeroBased + 1).ToString("00");
    public string FileName => Video.FileName;

    public VideoStatus Status => Video.Status;
    public VideoResultKind ResultKind => Video.ResultKind;
    public string StatusText => Video.StatusDisplayText;
    public Brush StatusBrush => BrushHelper.ForVideoStatus(Video.ResultKind == VideoResultKind.None ? Video.Status : VideoStatus.Completed);

    /// <summary>粗剪状态（已粗剪 / 未粗剪）：点过「保留 / 放弃」才叫已粗剪。</summary>
    public string TrimStatusText => Video.TrimStatusText;
    public Brush TrimStatusBrush => BrushHelper.ForVideoStatus(Video.IsTrimFinished ? VideoStatus.Completed : VideoStatus.Pending);
    /// <summary>原片段处理结果（保留 / 放弃 / 未选）。</summary>
    public string OriginalStatusText => Video.OriginalHandlingText;
    public Brush OriginalStatusBrush => Video.ResultKind switch
    {
        VideoResultKind.FullSaved => BrushHelper.ForVideoStatus(VideoStatus.Completed),
        VideoResultKind.Trimmed => Resource("AccentHoverBrush", "#9E7DFA"),
        _ => BrushHelper.ForVideoStatus(VideoStatus.Pending)
    };
    public string DurationText => Video.DurationMs > 0 ? TimeFormatter.FormatCompact(Video.DurationMs) : "--:--";
    private static Brush Resource(string key, string fallback) =>
        System.Windows.Application.Current?.TryFindResource(key) as Brush ?? new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallback));

    public bool IsCurrent
    {
        get => _isCurrent;
        set => SetProperty(ref _isCurrent, value);
    }

    public int ClipCount
    {
        get => _clipCount;
        set
        {
            if (!SetProperty(ref _clipCount, value)) return;
            OnPropertyChanged(nameof(ClipCountText));
            OnPropertyChanged(nameof(HasClipsBadge));
        }
    }

    public bool HasClipsBadge => _clipCount > 0;
    public string ClipCountText => $"{_clipCount} 段";

    public string MetaText
    {
        get
        {
            string dur = Video.DurationMs > 0 ? TimeFormatter.FormatCompact(Video.DurationMs) : "--:--";
            return $"{StatusText} · {dur}";
        }
    }

    public void Refresh()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ResultKind));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusBrush));
        OnPropertyChanged(nameof(TrimStatusText));
        OnPropertyChanged(nameof(TrimStatusBrush));
        OnPropertyChanged(nameof(OriginalStatusText));
        OnPropertyChanged(nameof(OriginalStatusBrush));
        OnPropertyChanged(nameof(MetaText));
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(ClipCountText));
        OnPropertyChanged(nameof(HasClipsBadge));
    }
}
