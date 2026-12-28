using System.Collections.ObjectModel;
using System.IO;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public sealed class SpeedOption
{
    public double Value { get; init; }
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

public sealed class ThemeOption
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public override string ToString() => Label;
}

/// <summary>设置窗口（第一阶段）：默认目录、递归、默认标签预设、默认速度、自动保存、主题、FFmpeg 路径与检测。</summary>
public sealed class SettingsViewModel : ObservableObject
{
    private readonly AppSettings _original;
    private readonly IFfmpegTools _tools;
    private readonly IDialogService _dialogs;
    private string _statusMessage = "";
    private bool _statusIsError;
    private bool _isDetecting;

    public ObservableCollection<PresetOption> PresetOptions { get; } = new();
    public ObservableCollection<SpeedOption> SpeedOptions { get; } = new();
    public ObservableCollection<ThemeOption> ThemeOptions { get; } = new();

    public string InputDirectory { get; set; } = "";
    public string OutputDirectory { get; set; } = "";
    public bool Recursive { get; set; }
    public bool AutoSave { get; set; }
    public int SelectedPresetIndex { get; set; }
    public int SelectedSpeedIndex { get; set; }
    public int SelectedThemeIndex { get; set; }
    public string FfmpegPath { get; set; } = "";
    public string FfprobePath { get; set; } = "";

    public string DetectMessage { get; private set; } = "";
    public bool DetectOk { get; private set; }
    public bool IsDetecting
    {
        get => _isDetecting;
        private set => SetProperty(ref _isDetecting, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatusMessage)); }
    }
    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    public string DataDirectoryHint { get; }

    public RelayCommand BrowseInputCommand { get; }
    public RelayCommand BrowseOutputCommand { get; }
    public RelayCommand BrowseFfmpegCommand { get; }
    public RelayCommand BrowseFfprobeCommand { get; }
    public AsyncRelayCommand DetectCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand CancelCommand { get; }

    public event Action<bool>? CloseRequested;

    public SettingsViewModel(AppSettings current, IFfmpegTools tools, IDialogService dialogs, IReadOnlyList<TagPreset> presets, string dataDirectory)
    {
        _original = current.Clone();
        _tools = tools;
        _dialogs = dialogs;
        DataDirectoryHint = "数据目录：" + dataDirectory;

        InputDirectory = current.DefaultInputDirectory;
        OutputDirectory = current.DefaultOutputDirectory;
        Recursive = current.RecursiveScan;
        AutoSave = current.AutoSave;
        FfmpegPath = current.FfmpegPath;
        FfprobePath = current.FfprobePath;

        PresetOptions.Add(new PresetOption { PresetId = null, Name = "（不设默认预设）" });
        foreach (var p in presets.OrderBy(p => p.SortOrder))
            PresetOptions.Add(new PresetOption { PresetId = p.Id, Name = p.Name, TagIds = p.TagIds.ToList() });
        SelectedPresetIndex = Math.Max(0, PresetOptions.ToList().FindIndex(o => o.PresetId == current.DefaultTagPresetId));

        foreach (var speed in PlaybackSpeeds.All)
            SpeedOptions.Add(new SpeedOption { Value = speed, Label = (speed == 1.0 ? "1.0×（原速）" : speed.ToString("0.##") + "×") });
        int si = PlaybackSpeeds.All.ToList().FindIndex(s => Math.Abs(s - current.DefaultPlaybackSpeed) < 0.001);
        SelectedSpeedIndex = si < 0 ? 2 : si;

        foreach (var (id, title) in ThemeNames.All)
            ThemeOptions.Add(new ThemeOption { Id = id, Label = title });
        SelectedThemeIndex = Math.Max(0, ThemeOptions.ToList().FindIndex(t => t.Id == ThemeNames.Normalize(current.Theme)));

        BrowseInputCommand = new RelayCommand(BrowseInput);
        BrowseOutputCommand = new RelayCommand(BrowseOutput);
        BrowseFfmpegCommand = new RelayCommand(() => BrowseExe(true));
        BrowseFfprobeCommand = new RelayCommand(() => BrowseExe(false));
        DetectCommand = new AsyncRelayCommand(DetectAsync);
        SaveCommand = new RelayCommand(Save);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));

        // 打开时先显示当前生效的工具状态
        DetectMessage = $"当前使用：FFmpeg = {tools.FfmpegPath} · FFprobe = {tools.FfprobePath}";
        DetectOk = true;
    }

    private void BrowseInput()
    {
        var picked = _dialogs.PickFolder("选择默认输入文件夹", InputDirectory);
        if (picked is not null) { InputDirectory = picked; OnPropertyChanged(nameof(InputDirectory)); }
    }

    private void BrowseOutput()
    {
        var picked = _dialogs.PickFolder("选择默认输出文件夹", OutputDirectory);
        if (picked is not null) { OutputDirectory = picked; OnPropertyChanged(nameof(OutputDirectory)); }
    }

    private void BrowseExe(bool ffmpeg)
    {
        var initial = ffmpeg ? FfmpegPath : FfprobePath;
        string? dir = null;
        if (!string.IsNullOrWhiteSpace(initial))
        {
            try { dir = Path.GetDirectoryName(initial); } catch { dir = null; }
        }
        var picked = _dialogs.PickFile(ffmpeg ? "选择 ffmpeg.exe" : "选择 ffprobe.exe", "可执行文件 (*.exe)|*.exe|所有文件 (*.*)|*.*", string.IsNullOrWhiteSpace(dir) ? null : dir);
        if (picked is null) return;
        if (ffmpeg) { FfmpegPath = picked; OnPropertyChanged(nameof(FfmpegPath)); }
        else { FfprobePath = picked; OnPropertyChanged(nameof(FfprobePath)); }
    }

    private async Task DetectAsync()
    {
        if (IsDetecting) return;
        IsDetecting = true;
        DetectMessage = "正在检测 FFmpeg / FFprobe…";
        DetectOk = false;
        OnPropertyChanged(nameof(DetectMessage));
        OnPropertyChanged(nameof(DetectOk));
        try
        {
            var result = await _tools.DetectAsync(FfmpegPath, FfprobePath);
            DetectOk = result.Success;
            if (result.Success)
            {
                DetectOk = true;
                DetectMessage = $"检测通过：{result.Summary}\nFFmpeg：{result.FfmpegPath}\nFFprobe：{result.FfprobePath}" + (result.IsBundled ? "\n（使用的是软件内置的 FFmpeg）" : "");
            }
            else
            {
                DetectMessage = "检测失败：" + result.ErrorMessage;
            }
            OnPropertyChanged(nameof(DetectMessage));
            OnPropertyChanged(nameof(DetectOk));
        }
        catch (Exception ex)
        {
            DetectOk = false;
            DetectMessage = "检测失败：" + ex.Message;
            OnPropertyChanged(nameof(DetectMessage));
            OnPropertyChanged(nameof(DetectOk));
        }
        finally
        {
            IsDetecting = false;
        }
    }

    private void Save()
    {
        var input = (InputDirectory ?? "").Trim();
        var output = (OutputDirectory ?? "").Trim();
        if (input.Length > 0 && output.Length > 0)
        {
            var check = PathSafety.ValidateInputOutput(input, output);
            if (!check.IsValid)
            {
                StatusIsError = true;
                StatusMessage = check.Message;
                return;
            }
        }
        CloseRequested?.Invoke(true);
    }

    public AppSettings BuildResult()
    {
        var s = _original.Clone();
        s.DefaultInputDirectory = (InputDirectory ?? "").Trim();
        s.DefaultOutputDirectory = (OutputDirectory ?? "").Trim();
        s.RecursiveScan = Recursive;
        s.AutoSave = AutoSave;
        s.FfmpegPath = (FfmpegPath ?? "").Trim().Trim('"');
        s.FfprobePath = (FfprobePath ?? "").Trim().Trim('"');
        s.DefaultTagPresetId = SelectedPresetIndex > 0 && SelectedPresetIndex < PresetOptions.Count ? PresetOptions[SelectedPresetIndex].PresetId : null;
        s.DefaultPlaybackSpeed = SelectedSpeedIndex >= 0 && SelectedSpeedIndex < SpeedOptions.Count ? SpeedOptions[SelectedSpeedIndex].Value : 1.0;
        s.Theme = SelectedThemeIndex >= 0 && SelectedThemeIndex < ThemeOptions.Count ? ThemeOptions[SelectedThemeIndex].Id : ThemeNames.Dark;
        return s;
    }
}
