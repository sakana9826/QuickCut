using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;

namespace QuickCut.App.ViewModels;

/// <summary>清晰度下拉框选项。</summary>
public sealed class FormatOption
{
    public MediaFormat Format { get; init; } = new();

    public string Label => string.IsNullOrWhiteSpace(Format.Label)
        ? (string.IsNullOrWhiteSpace(Format.Id) ? "最佳画质（自动）" : Format.Id)
        : Format.Label;

    public override string ToString() => Label;
}

/// <summary>在线队列中的一条视频（对应一个 DownloadTask），负责展示与操作。</summary>
public sealed class OnlineItemViewModel : ObservableObject
{
    private readonly OnlineViewModel _owner;
    private DownloadTask _task;
    private ImageSource? _thumbnail;
    private bool _suppressFormatChange;
    private FormatOption? _selectedFormatOption;
    private string _formatSignature = "";

    public OnlineItemViewModel(OnlineViewModel owner, DownloadTask task)
    {
        _owner = owner;
        _task = task.Clone();
        BuildFormats();
        ThumbnailImage = ImageLoader.Load(_task.ThumbnailPath, 320);

        DownloadCommand = new AsyncRelayCommand(() => _owner.DownloadItemAsync(this), () => CanDownload);
        RetryCommand = new AsyncRelayCommand(() => _owner.RetryItemAsync(this), () => CanDownload);
        CancelCommand = new RelayCommand(() => _owner.CancelItem(this), () => CanCancel);
        RemoveCommand = new AsyncRelayCommand(() => _owner.RemoveItemAsync(this), () => CanRemove);
        CutCommand = new AsyncRelayCommand(() => _owner.StartCutForItemAsync(this), () => CanCut);
    }

    internal DownloadTask TaskSnapshot => _task;

    public string Id => _task.Id;
    public int SortOrder => _task.SortOrder;
    public string Url => _task.Url;
    public string Title => string.IsNullOrWhiteSpace(_task.Title) ? "在线视频" : _task.Title;
    public string Uploader => _task.Uploader ?? "";
    public bool HasUploader => !string.IsNullOrWhiteSpace(_task.Uploader);
    public string PlatformLabel => _task.PlatformLabel;
    public string DurationText => _task.DurationMs > 0 ? MediaFormat.FormatDuration((long)Math.Round(_task.DurationMs / 1000.0)) : "";

    public string FormatLabel => string.IsNullOrWhiteSpace(_task.FormatLabel) ? "最佳画质（自动）" : _task.FormatLabel;
    public bool IsAudioMode => _task.MediaMode == MediaMode.Audio;
    public bool IsVideoMode => !IsAudioMode;
    public string ModeText => IsAudioMode ? "仅音频" : "视频";
    public string FormatFieldLabel => IsAudioMode ? "音频格式" : "清晰度";
    public double ProgressPercent => _task.ProgressPercent;
    public string Phase => string.IsNullOrWhiteSpace(_task.Phase) ? "" : _task.Phase;

    public string StatusText => DownloadText.DescribeStatus(_task);
    public string SpeedText => _task.IsDownloading && _task.SpeedBps is > 0 ? MediaFormat.FormatSpeed(_task.SpeedBps) : "";
    public string EtaText => _task.IsDownloading && _task.EtaSeconds is > 0
        ? "剩余 " + MediaFormat.FormatDuration((long)Math.Round(_task.EtaSeconds.Value))
        : "";
    public string ProgressDetailText
    {
        get
        {
            if (!_task.IsDownloading) return "";
            var parts = new List<string>();
            if (_task.DownloadedBytes is > 0) parts.Add(MediaFormat.FormatBytes(_task.DownloadedBytes.Value) + (_task.TotalBytes is > 0 ? " / " + MediaFormat.FormatBytes(_task.TotalBytes.Value) : ""));
            if (SpeedText.Length > 0) parts.Add(SpeedText);
            if (EtaText.Length > 0) parts.Add(EtaText);
            return string.Join(" · ", parts);
        }
    }
    public string SizeText => _task.FileSizeBytes > 0
        ? MediaFormat.FormatBytes(_task.FileSizeBytes)
        : (_task.EstimatedSizeBytes is > 0 ? "约 " + MediaFormat.FormatBytes(_task.EstimatedSizeBytes.Value) : "");

    public string? ErrorText => _task.Status == DownloadStatus.Failed ? (_task.ErrorMessage ?? "下载失败，请重试。") : null;
    public bool HasError => _task.Status == DownloadStatus.Failed && !string.IsNullOrWhiteSpace(ErrorText);

    public bool IsDownloading => _task.IsDownloading;
    public bool IsCompleted => _task.IsCompleted;
    public bool IsFailed => _task.Status == DownloadStatus.Failed;
    public bool IsCancelled => _task.Status == DownloadStatus.Cancelled;
    public bool IsReady => _task.Status == DownloadStatus.Ready;

    public bool CanDownload => _task.Status is DownloadStatus.Ready or DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanCancel => _task.IsDownloading;
    public bool CanRemove => !_task.IsDownloading;
    public bool CanSelectFormat => _task.Status is DownloadStatus.Ready or DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool CanCut => _task.IsCompleted && !string.IsNullOrWhiteSpace(_task.FilePath) && File.Exists(_task.FilePath);
    public bool ShowDownloadButton => _task.Status == DownloadStatus.Ready;
    public bool ShowRetryButton => _task.Status is DownloadStatus.Failed or DownloadStatus.Cancelled;
    public bool ShowCancelButton => _task.IsDownloading;
    public bool ShowCutButton => CanCut;
    public bool ShowCompleted => _task.IsCompleted;

    public ImageSource? ThumbnailImage
    {
        get => _thumbnail;
        private set { if (SetProperty(ref _thumbnail, value)) OnPropertyChanged(nameof(HasThumbnail)); }
    }
    public bool HasThumbnail => _thumbnail is not null;

    public ObservableCollection<FormatOption> FormatOptions { get; } = new();
    public bool HasFormatOptions => FormatOptions.Count > 1;

    public int SelectedFormatIndex => _selectedFormatOption is null ? -1 : FormatOptions.IndexOf(_selectedFormatOption);

    public FormatOption? SelectedFormatOption
    {
        get => _selectedFormatOption;
        set
        {
            if (ReferenceEquals(_selectedFormatOption, value)) return;
            _selectedFormatOption = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedFormatIndex));
            if (_suppressFormatChange || value is null) return;
            if (!CanSelectFormat) return;
            if (IsAudioMode) _ = _owner.ChangeAudioFormatAsync(this, value.Format.Id);
            else _ = _owner.ChangeFormatAsync(this, value.Format);
        }
    }

    public AsyncRelayCommand DownloadCommand { get; }
    public AsyncRelayCommand RetryCommand { get; }
    public RelayCommand CancelCommand { get; }
    public AsyncRelayCommand RemoveCommand { get; }
    public AsyncRelayCommand CutCommand { get; }

    public void Update(DownloadTask task)
    {
        _task = task.Clone();
        BuildFormats();
        ThumbnailImage = ImageLoader.Load(_task.ThumbnailPath, 320);
        RaiseAll(
            nameof(Id), nameof(SortOrder), nameof(Url), nameof(Title), nameof(Uploader), nameof(HasUploader), nameof(PlatformLabel),
            nameof(DurationText), nameof(FormatLabel), nameof(ProgressPercent), nameof(Phase), nameof(StatusText),
            nameof(SpeedText), nameof(EtaText), nameof(ProgressDetailText), nameof(SizeText), nameof(ErrorText),
            nameof(HasError), nameof(IsDownloading), nameof(IsCompleted), nameof(IsFailed), nameof(IsCancelled),
            nameof(IsReady), nameof(CanDownload), nameof(CanCancel), nameof(CanRemove), nameof(CanSelectFormat),
            nameof(CanCut), nameof(ShowDownloadButton), nameof(ShowRetryButton), nameof(ShowCancelButton),
            nameof(ShowCutButton), nameof(ShowCompleted), nameof(SelectedFormatOption), nameof(SelectedFormatIndex),
            nameof(IsAudioMode), nameof(IsVideoMode), nameof(ModeText), nameof(FormatFieldLabel), nameof(HasFormatOptions));
    }

    public void ReloadThumbnail()
    {
        ThumbnailImage = ImageLoader.Load(_task.ThumbnailPath, 320);
    }

    private void BuildFormats()
    {
        if (IsAudioMode)
        {
            var audioSig = "audio#" + AudioFormats.Normalize(_task.AudioFormat);
            if (audioSig == _formatSignature && FormatOptions.Count > 0) return;
            _formatSignature = audioSig;
            _suppressFormatChange = true;
            try
            {
                FormatOptions.Clear();
                foreach (var (id, title) in AudioFormats.All)
                    FormatOptions.Add(new FormatOption { Format = new MediaFormat { Id = id, Label = title, Extension = id == AudioFormats.Original ? "m4a" : id, IsBest = id == AudioFormats.Original } });
                var current = AudioFormats.Normalize(_task.AudioFormat);
                _selectedFormatOption = FormatOptions.FirstOrDefault(o => string.Equals(o.Format.Id, current, StringComparison.OrdinalIgnoreCase)) ?? FormatOptions.FirstOrDefault();
            }
            finally { _suppressFormatChange = false; }
            return;
        }

        var signature = string.Join("|", _task.Formats.Select(f => f.Id)) + "#" + _task.FormatSelector;
        if (signature == _formatSignature && FormatOptions.Count > 0) return;
        _formatSignature = signature;
        _suppressFormatChange = true;
        try
        {
            FormatOptions.Clear();
            if (_task.Formats.Count > 0)
            {
                foreach (var f in _task.Formats)
                    FormatOptions.Add(new FormatOption { Format = f });
            }
            else
            {
                FormatOptions.Add(new FormatOption
                {
                    Format = new MediaFormat
                    {
                        Id = string.IsNullOrWhiteSpace(_task.FormatSelector) ? "best" : _task.FormatSelector,
                        Label = FormatLabel,
                        Extension = _task.Extension ?? "mp4",
                        Width = _task.VideoWidth,
                        Height = _task.VideoHeight,
                        EstimatedSizeBytes = _task.EstimatedSizeBytes,
                        IsBest = true
                    }
                });
            }
            var selected = FormatOptions.FirstOrDefault(o => string.Equals(o.Format.Id, _task.FormatSelector, StringComparison.OrdinalIgnoreCase))
                           ?? FormatOptions.FirstOrDefault();
            _selectedFormatOption = selected;
        }
        finally
        {
            _suppressFormatChange = false;
        }
    }
}
