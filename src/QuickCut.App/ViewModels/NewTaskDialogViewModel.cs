using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Models;
using QuickCut.Core.OnlineMedia;
using QuickCut.Core.OnlineMedia.Models;
using QuickCut.Core.OnlineMedia.Resolver;
using QuickCut.Core.OnlineMedia.Services;
using QuickCut.Core.Services;
using Serilog;

namespace QuickCut.App.ViewModels;

/// <summary>
/// 统一「＋ 新建任务」弹窗：第一步选择任务来源（本地视频 / 在线视频），
/// 第二步只展示所选来源对应的配置，确认后复用现有任务创建与解析服务。
/// </summary>
public sealed class NewTaskDialogViewModel : ObservableObject
{
    private readonly MainViewModel _owner;
    private readonly IDialogService _dialogs;
    private readonly VideoScanner _scanner;
    private readonly IOnlineMediaResolver _resolver;

    private int _step = 1;
    private string _source = "local";
    private string _inputDirectory = "";
    private string _outputDirectory = "";
    private bool _recursive;
    private string _scanSummary = "";
    private string _statusMessage = "";
    private bool _statusIsError;
    private bool _isBusy;
    private string _urlInput = "";
    private bool _isAudioMode;
    private int _selectedFormatIndex;
    private int _selectedAudioFormatIndex;
    private OnlineMediaInfo? _parsedInfo;
    private bool _hasParsed;
    private List<MediaFormat> _parsedFormats = new();

    public event Action<bool>? CloseRequested;

    public ObservableCollection<string> ScannedFiles { get; } = new();
    public IReadOnlyList<string> AudioFormatLabels { get; } = AudioFormats.All.Select(a => a.Title).ToList();
    public IReadOnlyList<string> VideoFormatLabels { get; private set; } = Array.Empty<string>();

    public NewTaskDialogViewModel(
        MainViewModel owner,
        IDialogService dialogs,
        VideoScanner scanner,
        IOnlineMediaResolver resolver,
        string? initialSource = null)
    {
        _owner = owner;
        _dialogs = dialogs;
        _scanner = scanner;
        _resolver = resolver;

        _inputDirectory = !string.IsNullOrWhiteSpace(owner.Home.InputDirectory)
            ? owner.Home.InputDirectory
            : owner.Settings.DefaultInputDirectory;
        _outputDirectory = !string.IsNullOrWhiteSpace(owner.Home.OutputDirectory)
            ? owner.Home.OutputDirectory
            : owner.Settings.DefaultOutputDirectory;
        _recursive = owner.Settings.RecursiveScan;

        var fmt = AudioFormats.Normalize(owner.Settings.AudioFormat);
        for (int i = 0; i < AudioFormats.All.Count; i++)
            if (AudioFormats.All[i].Id == fmt) { _selectedAudioFormatIndex = i; break; }

        ChooseLocalCommand = new RelayCommand(() => ChooseSource("local"));
        ChooseOnlineCommand = new RelayCommand(() => ChooseSource("online"));
        BackCommand = new RelayCommand(Back);
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));
        BrowseLocalInputCommand = new RelayCommand(BrowseLocalInput);
        BrowseLocalOutputCommand = new RelayCommand(BrowseLocalOutput);
        ScanLocalCommand = new AsyncRelayCommand(ScanLocalAsync, () => !IsBusy, ex => SetStatus("扫描失败：" + ex.Message, true));
        PasteUrlCommand = new RelayCommand(PasteUrl);
        ParseOnlineCommand = new AsyncRelayCommand(ParseOnlineAsync, () => !IsBusy, ex => SetStatus("解析失败：" + ex.Message, true));
        CreateCommand = new AsyncRelayCommand(CreateAsync, () => !IsBusy && CanCreate, ex => SetStatus("创建任务失败：" + ex.Message, true));
        SetModeCommand = new RelayCommand<string>(mode => IsAudioMode = string.Equals(mode, "audio", StringComparison.OrdinalIgnoreCase));

        if (string.Equals(initialSource, "local", StringComparison.OrdinalIgnoreCase))
            ChooseSource("local");
        else if (string.Equals(initialSource, "online", StringComparison.OrdinalIgnoreCase))
            ChooseSource("online");
    }

    // ===== 步骤与来源 =====

    public int Step
    {
        get => _step;
        private set
        {
            if (!SetProperty(ref _step, value)) return;
            OnPropertyChanged(nameof(IsStep1));
            OnPropertyChanged(nameof(IsStep2Local));
            OnPropertyChanged(nameof(IsStep2Online));
            OnPropertyChanged(nameof(IsStep2));
            OnPropertyChanged(nameof(StepTitle));
            OnPropertyChanged(nameof(StepSubtitle));
            OnPropertyChanged(nameof(CanCreate));
        }
    }
    public bool IsStep1 => _step == 1;
    public bool IsStep2 => _step == 2;
    public bool IsStep2Local => _step == 2 && _source == "local";
    public bool IsStep2Online => _step == 2 && _source == "online";
    public bool IsLocalSource => _source == "local";
    public bool IsOnlineSource => _source == "online";

    public string StepTitle => IsStep1 ? "新建任务" : (IsLocalSource ? "新建本地视频任务" : (IsAudioMode ? "新建在线音频任务" : "新建在线视频任务"));
    public string StepSubtitle => IsStep1
        ? "先选择任务来源；所有任务都会统一出现在首页任务列表中"
        : (IsLocalSource
            ? "选择输入与输出文件夹并扫描视频，确认后创建任务"
            : (IsAudioMode
                ? "粘贴链接解析音频信息，选择音频格式后创建仅音频任务"
                : "粘贴链接解析视频信息，选择视频或仅音频模式及对应配置"));

    private void ChooseSource(string source)
    {
        _source = source;
        OnPropertyChanged(nameof(IsLocalSource));
        OnPropertyChanged(nameof(IsOnlineSource));
        SetStatus("", false);
        Step = 2;
    }

    private void Back()
    {
        SetStatus("", false);
        Step = 1;
    }

    // ===== 本地视频配置 =====

    public string InputDirectory
    {
        get => _inputDirectory;
        set { if (SetProperty(ref _inputDirectory, value ?? "")) { ClearScan(); } }
    }
    public string OutputDirectory
    {
        get => _outputDirectory;
        set => SetProperty(ref _outputDirectory, value ?? "");
    }
    public bool Recursive
    {
        get => _recursive;
        set { if (SetProperty(ref _recursive, value)) ClearScan(); }
    }
    public string ScanSummary
    {
        get => _scanSummary;
        private set => SetProperty(ref _scanSummary, value);
    }
    public bool HasScanned => ScannedFiles.Count > 0;
    public bool CanCreateLocal => HasScanned && !string.IsNullOrWhiteSpace(InputDirectory) && !string.IsNullOrWhiteSpace(OutputDirectory);

    private void ClearScan()
    {
        ScannedFiles.Clear();
        ScanSummary = "";
        OnPropertyChanged(nameof(HasScanned));
        OnPropertyChanged(nameof(CanCreateLocal));
        OnPropertyChanged(nameof(CanCreate));
    }

    private void BrowseLocalInput()
    {
        var picked = _dialogs.PickFolder("选择输入文件夹（放原视频）", InputDirectory);
        if (string.IsNullOrWhiteSpace(picked)) return;
        InputDirectory = picked;
        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            try
            {
                var parent = Path.GetDirectoryName(picked.TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parent)) OutputDirectory = Path.Combine(parent, "QuickCut导出");
            }
            catch { /* 忽略 */ }
        }
    }

    private void BrowseLocalOutput()
    {
        var picked = _dialogs.PickFolder("选择输出文件夹（统一存放导出片段）", OutputDirectory);
        if (string.IsNullOrWhiteSpace(picked)) return;
        OutputDirectory = picked;
    }

    private async Task ScanLocalAsync()
    {
        string input;
        try { input = PathSafety.NormalizeDirectory(InputDirectory); }
        catch (Exception ex) { SetStatus("输入文件夹路径无效：" + ex.Message, true); return; }
        if (!Directory.Exists(input)) { SetStatus("输入文件夹不存在：" + input, true); return; }

        var files = _scanner.Scan(input, Recursive);
        ScannedFiles.Clear();
        foreach (var f in files.Take(30))
        {
            try { ScannedFiles.Add(Path.GetFileName(f)); }
            catch { ScannedFiles.Add(f); }
        }
        ScanSummary = files.Count == 0
            ? "没有找到支持的视频（MP4 / MOV / MKV / AVI）"
            : $"扫描到 {files.Count} 个视频" + (files.Count > 30 ? "（仅预览前 30 个）" : "");
        SetStatus(files.Count > 0 ? "扫描完成，确认后将创建任务并显示在首页。" : ScanSummary, files.Count == 0);
        OnPropertyChanged(nameof(HasScanned));
        OnPropertyChanged(nameof(CanCreateLocal));
        OnPropertyChanged(nameof(CanCreate));
        await Task.CompletedTask;
    }

    // ===== 在线视频配置 =====

    public string UrlInput
    {
        get => _urlInput;
        set { if (SetProperty(ref _urlInput, value ?? "")) OnPropertyChanged(nameof(CanParseOnline)); }
    }
    public bool CanParseOnline => !string.IsNullOrWhiteSpace(UrlInput) && !IsBusy;

    public bool IsAudioMode
    {
        get => _isAudioMode;
        set
        {
            if (!SetProperty(ref _isAudioMode, value)) return;
            OnPropertyChanged(nameof(IsVideoMode));
            OnPropertyChanged(nameof(ModeHint));
            OnPropertyChanged(nameof(StepTitle));
            OnPropertyChanged(nameof(StepSubtitle));
            OnPropertyChanged(nameof(CanCreate));
        }
    }
    public bool IsVideoMode => !_isAudioMode;
    public string ModeHint => IsAudioMode
        ? "仅音频模式：只下载最佳音频流（bestaudio）；默认保留原始编码，不额外转码；进入音频粗剪（波形 + I/O 打点）。"
        : "视频模式：下载视频（含音频），可选清晰度；下载完成后进入视频粗剪。";

    public int SelectedAudioFormatIndex
    {
        get => _selectedAudioFormatIndex;
        set => SetProperty(ref _selectedAudioFormatIndex, Math.Clamp(value, 0, AudioFormatLabels.Count - 1));
    }
    public string SelectedAudioFormatId => AudioFormats.All[Math.Clamp(_selectedAudioFormatIndex, 0, AudioFormats.All.Count - 1)].Id;

    public int SelectedFormatIndex
    {
        get => _selectedFormatIndex;
        set => SetProperty(ref _selectedFormatIndex, Math.Clamp(value, 0, Math.Max(0, VideoFormatLabels.Count - 1)));
    }
    public MediaFormat? SelectedVideoFormat => !IsAudioMode && _selectedFormatIndex >= 0 && _selectedFormatIndex < _parsedFormats.Count
        ? _parsedFormats[_selectedFormatIndex]
        : null;

    public bool HasParsed
    {
        get => _hasParsed;
        private set { if (SetProperty(ref _hasParsed, value)) OnPropertyChanged(nameof(CanCreate)); }
    }
    public string ParsedTitle => _parsedInfo?.Title ?? "";
    public string ParsedAuthor => _parsedInfo?.Uploader ?? "";
    public string ParsedPlatform => _parsedInfo?.PlatformLabel ?? "";
    public string ParsedDurationText => _parsedInfo?.DurationText ?? "";
    public string ParsedSummary => _parsedInfo is null ? "" : $"{ParsedPlatform} · {ParsedTitle}" +
        (string.IsNullOrWhiteSpace(ParsedAuthor) ? "" : $" · {ParsedAuthor}") +
        (string.IsNullOrWhiteSpace(ParsedDurationText) ? "" : $" · {ParsedDurationText}");

    private void PasteUrl()
    {
        try
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text)) { SetStatus("剪贴板里没有文字。", true); return; }
            UrlInput = text.Trim();
            SetStatus("", false);
        }
        catch (Exception ex) { SetStatus("读取剪贴板失败：" + ex.Message, true); }
    }

    private async Task ParseOnlineAsync()
    {
        var url = (UrlInput ?? "").Trim();
        if (url.Length == 0) { SetStatus("请先粘贴视频链接。", true); return; }
        IsBusy = true;
        HasParsed = false;
        SetStatus("正在解析视频信息，请稍候…", false);
        try
        {
            var info = await _resolver.GetVideoInfoAsync(url);
            _parsedInfo = info;
            _parsedFormats = info.Formats ?? new List<MediaFormat>();
            VideoFormatLabels = _parsedFormats.Select(f => f.Label).ToList();
            _selectedFormatIndex = 0;
            OnPropertyChanged(nameof(VideoFormatLabels));
            OnPropertyChanged(nameof(SelectedFormatIndex));
            OnPropertyChanged(nameof(ParsedTitle));
            OnPropertyChanged(nameof(ParsedAuthor));
            OnPropertyChanged(nameof(ParsedPlatform));
            OnPropertyChanged(nameof(ParsedDurationText));
            OnPropertyChanged(nameof(ParsedSummary));
            HasParsed = true;
            SetStatus($"解析成功：{ParsedPlatform} · {ParsedTitle}" + (VideoFormatLabels.Count > 0 ? $" · {VideoFormatLabels.Count} 档清晰度" : ""), false);
        }
        catch (OnlineMediaException ex)
        {
            Log.Warning("新建任务解析失败：{Message}", ex.Message);
            SetStatus(ex.Message, true);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "新建任务解析异常");
            SetStatus(OnlineErrorMapper.ParseFallback, true);
        }
        finally { IsBusy = false; }
    }

    // ===== 创建 =====

    public bool CanCreate => !IsBusy && (IsLocalSource ? CanCreateLocal : HasParsed);

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanCreate));
            OnPropertyChanged(nameof(CanParseOnline));
        }
    }
    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatus)); }
    }
    public bool HasStatus => !string.IsNullOrEmpty(StatusMessage);
    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    private void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message ?? "";
    }

    public RelayCommand ChooseLocalCommand { get; }
    public RelayCommand ChooseOnlineCommand { get; }
    public RelayCommand BackCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand BrowseLocalInputCommand { get; }
    public RelayCommand BrowseLocalOutputCommand { get; }
    public AsyncRelayCommand ScanLocalCommand { get; }
    public RelayCommand PasteUrlCommand { get; }
    public AsyncRelayCommand ParseOnlineCommand { get; }
    public AsyncRelayCommand CreateCommand { get; }
    public RelayCommand<string> SetModeCommand { get; }

    private async Task CreateAsync()
    {
        if (IsLocalSource)
        {
            var (ok, error, _, _) = await _owner.CreateLocalTaskAsync(InputDirectory, OutputDirectory, Recursive);
            if (ok) CloseRequested?.Invoke(true);
            else SetStatus(error, true);
            return;
        }

        var url = (UrlInput ?? "").Trim();
        if (url.Length == 0) { SetStatus("请先粘贴视频链接。", true); return; }
        IsBusy = true;
        SetStatus("正在创建在线任务…", false);
        try
        {
            var (ok, error) = await _owner.CreateOnlineTaskAsync(
                url,
                IsAudioMode ? MediaMode.Audio : MediaMode.Video,
                SelectedAudioFormatId,
                SelectedVideoFormat);
            if (ok) CloseRequested?.Invoke(true);
            else SetStatus(error, true);
        }
        finally { IsBusy = false; }
    }
}
