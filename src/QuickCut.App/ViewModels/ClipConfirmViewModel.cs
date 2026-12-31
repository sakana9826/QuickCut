using System.Collections.ObjectModel;
using QuickCut.App.Infrastructure;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public sealed class PresetOption
{
    public string? PresetId { get; init; }
    public string Name { get; init; } = "";
    public IReadOnlyList<string> TagIds { get; init; } = Array.Empty<string>();
    public override string ToString() => Name;
}

/// <summary>
/// 片段编辑窗口（点击待导出片段卡片打开）：预览范围、自动文件名、标签多选/搜索/预设，并可直接新建标签。
/// 也保留创建模式构造函数用于兼容旧流程。
/// </summary>
public sealed class ClipConfirmViewModel : ObservableObject
{
    private readonly VideoItem _video;
    private readonly long _inMs;
    private readonly long _outMs;
    private readonly int _number;
    private readonly AppSettings _settings;
    private readonly Func<string, Task<TagDefinition?>>? _createTagAsync;
    private readonly List<TagChipViewModel> _allChips = new();
    private readonly List<PresetOption> _presets = new();
    private string _tagSearch = "";
    private int _selectedPresetIndex;
    private bool _rememberSelection = true;
    private bool _suppressPresetApply;
    private bool _isAddingTag;
    private string _newTagName = "";
    private string _newTagError = "";

    public ObservableCollection<TagChipViewModel> VisibleTags { get; } = new();
    public ObservableCollection<PresetOption> Presets { get; } = new();

    public string? ClipId { get; }
    public bool IsEditMode { get; }
    public string WindowTitle => IsEditMode ? "编辑片段" : "确认片段";
    public string ConfirmText => IsEditMode ? "保存修改" : "确认添加片段";
    public string FooterHint => IsEditMode ? "Enter 保存 · Esc 取消" : "Enter 确认 · Esc 取消（保留标记）";
    public string FileNameLabel => "片段文件名（自动生成）";

    public string VideoTitle => _video.FileName;
    public string StartText => TimeFormatter.Format(_inMs);
    public string EndText => TimeFormatter.Format(_outMs);
    public string DurationText => TimeFormatter.FormatDurationText(_outMs - _inMs);
    public string ClipNumberText => $"#{_number:000}";
    public string RequestedRangeText => $"{TimeFormatter.FormatCompact(_inMs)} – {TimeFormatter.FormatCompact(_outMs)}";

    public long PreviewStartMs => _inMs;
    public long PreviewEndMs => _outMs;
    public string PreviewPath => _video.FilePath;

    public string KeyframeNote { get; }
    public bool HasKeyframeNote => !string.IsNullOrEmpty(KeyframeNote);

    public string OverlapWarning { get; }
    public bool HasOverlapWarning => !string.IsNullOrEmpty(OverlapWarning);

    public RelayCommand ConfirmCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand StartAddTagCommand { get; }
    public AsyncRelayCommand ConfirmAddTagCommand { get; }
    public RelayCommand CancelAddTagCommand { get; }

    public event Action<bool>? CloseRequested;

    /// <summary>编辑已有片段：标签初始为片段当前标签，其他已有片段用于重叠提示。</summary>
    public ClipConfirmViewModel(
        VideoItem video,
        ClipItem clip,
        KeyframePlan plan,
        IReadOnlyList<TagDefinition> allTags,
        IReadOnlyList<TagPreset> presets,
        AppSettings settings,
        long durationMs,
        IReadOnlyList<ClipItem>? otherClips = null,
        Func<string, Task<TagDefinition?>>? createTagAsync = null)
        : this(video, clip.StartMs, clip.EndMs, otherClips ?? Array.Empty<ClipItem>(), plan, allTags, presets, settings,
            clip.Number, durationMs, createTagAsync, clip)
    {
    }

    /// <summary>新建片段（保留兼容：当前 Enter 直接加入列表，不再弹窗）。</summary>
    public ClipConfirmViewModel(
        VideoItem video,
        long inMs,
        long outMs,
        IReadOnlyList<ClipItem> existingClips,
        KeyframePlan plan,
        IReadOnlyList<TagDefinition> allTags,
        IReadOnlyList<TagPreset> presets,
        AppSettings settings,
        int clipNumber,
        long durationMs,
        Func<string, Task<TagDefinition?>>? createTagAsync = null)
        : this(video, inMs, outMs, existingClips, plan, allTags, presets, settings, clipNumber, durationMs, createTagAsync, null)
    {
    }

    private ClipConfirmViewModel(
        VideoItem video,
        long inMs,
        long outMs,
        IReadOnlyList<ClipItem> existingClips,
        KeyframePlan plan,
        IReadOnlyList<TagDefinition> allTags,
        IReadOnlyList<TagPreset> presets,
        AppSettings settings,
        int clipNumber,
        long durationMs,
        Func<string, Task<TagDefinition?>>? createTagAsync,
        ClipItem? editingClip)
    {
        _video = video;
        _inMs = inMs;
        _outMs = outMs;
        _number = clipNumber;
        _settings = settings;
        _createTagAsync = createTagAsync;
        IsEditMode = editingClip is not null;
        ClipId = editingClip?.Id;

        if (plan.Snapped)
        {
            KeyframeNote = $"起止点未落在关键帧上：流复制会向外对齐到最近的关键帧，实际导出约 " +
                           $"{TimeFormatter.Format(plan.ActualStartMs)} – {TimeFormatter.Format(plan.ActualEndMs)}" +
                           $"（{TimeFormatter.FormatDurationText(plan.ActualDurationMs)}）。不重新编码。";
        }
        else
        {
            KeyframeNote = "起止点恰好落在关键帧上：流复制可直接覆盖该区间，不重新编码。";
        }

        var overlaps = existingClips
            .Where(c => KeyframeExportPlanner.RangesOverlap(inMs, outMs, c.StartMs, c.EndMs))
            .OrderBy(c => c.Number)
            .ToList();
        OverlapWarning = overlaps.Count > 0
            ? "与已有片段 " + string.Join("、", overlaps.Select(c => $"#{c.Number:000}")) + " 重叠（导出内容会重复）。"
            : "";

        // 初始选中：编辑模式 = 片段当前标签；新建模式 = 上次选择 / 默认预设
        var tagIds = new HashSet<string>(allTags.Select(t => t.Id));
        HashSet<string> initial;
        if (editingClip is not null)
        {
            initial = new HashSet<string>(editingClip.Tags.Select(t => t.Id).Where(tagIds.Contains));
        }
        else
        {
            initial = new HashSet<string>(settings.LastSelectedTagIds.Where(tagIds.Contains));
            if (initial.Count == 0 && !string.IsNullOrWhiteSpace(settings.DefaultTagPresetId))
            {
                var def = presets.FirstOrDefault(p => p.Id == settings.DefaultTagPresetId);
                if (def is not null) initial.UnionWith(def.TagIds.Where(tagIds.Contains));
            }
        }

        foreach (var tag in allTags.OrderBy(t => t.SortOrder).ThenBy(t => t.Name))
        {
            _allChips.Add(new TagChipViewModel(tag, initial.Contains(tag.Id), OnChipChanged));
        }

        _presets.Add(new PresetOption { PresetId = null, Name = "不使用预设" });
        foreach (var p in presets.OrderBy(p => p.SortOrder))
            _presets.Add(new PresetOption { PresetId = p.Id, Name = p.Name, TagIds = p.TagIds.ToList() });
        foreach (var p in _presets) Presets.Add(p);

        ConfirmCommand = new RelayCommand(() => CloseRequested?.Invoke(true));
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));
        StartAddTagCommand = new RelayCommand(StartAddTag);
        ConfirmAddTagCommand = new AsyncRelayCommand(AddTagAsync);
        CancelAddTagCommand = new RelayCommand(CancelAddTag);

        RefreshVisibleTags();
        _suppressPresetApply = true;
        SelectedPresetIndex = 0;
        _suppressPresetApply = false;
    }

    public string FileName
    {
        get
        {
            var names = _allChips.Where(c => c.IsSelected && c.Tag.IncludeInFileName).Select(c => c.Tag.Name);
            return FileNameService.BuildClipFileName(_video.BaseName, names, _number, _video.Extension);
        }
    }

    public string SelectionSummary
    {
        get
        {
            int selected = _allChips.Count(c => c.IsSelected);
            if (selected == 0) return "未选择标签：文件名只包含原视频名称和编号";
            int inName = _allChips.Count(c => c.IsSelected && c.Tag.IncludeInFileName);
            return $"已选 {selected} 个标签 · 其中 {inName} 个参与命名";
        }
    }

    public IReadOnlyList<TagDefinition> SelectedTags =>
        _allChips.Where(c => c.IsSelected).Select(c => c.Tag).ToList();

    public string TagSearch
    {
        get => _tagSearch;
        set
        {
            if (!SetProperty(ref _tagSearch, value ?? "")) return;
            RefreshVisibleTags();
        }
    }

    public int SelectedPresetIndex
    {
        get => _selectedPresetIndex;
        set
        {
            if (!SetProperty(ref _selectedPresetIndex, value)) return;
            if (_suppressPresetApply) return;
            if (value <= 0 || value >= _presets.Count) return;
            var preset = _presets[value];
            var ids = new HashSet<string>(preset.TagIds);
            foreach (var chip in _allChips) chip.SetSelectedSilently(ids.Contains(chip.Id));
            OnSelectionChanged();
        }
    }

    public bool RememberSelection
    {
        get => _rememberSelection;
        set => SetProperty(ref _rememberSelection, value);
    }

    // ===== 直接新建标签 =====
    public bool IsAddingTag
    {
        get => _isAddingTag;
        private set => SetProperty(ref _isAddingTag, value);
    }

    public string NewTagName
    {
        get => _newTagName;
        set
        {
            if (!SetProperty(ref _newTagName, value ?? "")) return;
            if (_newTagError.Length > 0) NewTagError = "";
        }
    }

    public string NewTagError
    {
        get => _newTagError;
        private set
        {
            if (!SetProperty(ref _newTagError, value)) return;
            OnPropertyChanged(nameof(HasNewTagError));
        }
    }
    public bool HasNewTagError => !string.IsNullOrEmpty(_newTagError);

    public string NoTagsHint => _allChips.Count == 0
        ? "还没有标签：点击下方「＋ 新建标签」直接添加。"
        : "";

    private void StartAddTag()
    {
        NewTagName = "";
        NewTagError = "";
        IsAddingTag = true;
    }

    private void CancelAddTag()
    {
        IsAddingTag = false;
        NewTagName = "";
        NewTagError = "";
    }

    private async Task AddTagAsync()
    {
        var name = NewTagName.Trim();
        if (name.Length == 0) { NewTagError = "请输入标签名称"; return; }
        if (name.Length > 24) { NewTagError = "标签名称最多 24 个字"; return; }

        // 已存在同名标签：直接选中，不重复创建
        var existing = _allChips.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.IsSelected = true;
            CancelAddTag();
            return;
        }
        if (_createTagAsync is null) { NewTagError = "当前无法新建标签"; return; }
        try
        {
            var tag = await _createTagAsync(name);
            if (tag is null) { NewTagError = "新建标签失败"; return; }
            var chip = new TagChipViewModel(tag, true, OnChipChanged);
            _allChips.Add(chip);
            RefreshVisibleTags();
            OnSelectionChanged();
            CancelAddTag();
        }
        catch (Exception ex)
        {
            NewTagError = "新建标签失败：" + ex.Message;
        }
    }

    private void OnChipChanged()
    {
        OnSelectionChanged();
    }

    private void OnSelectionChanged()
    {
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(SelectionSummary));
    }

    private void RefreshVisibleTags()
    {
        var query = _tagSearch.Trim();
        VisibleTags.Clear();
        foreach (var chip in _allChips)
        {
            if (query.Length == 0 || chip.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                VisibleTags.Add(chip);
        }
        OnPropertyChanged(nameof(NoTagsHint));
    }
}
