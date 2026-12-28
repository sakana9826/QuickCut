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

/// <summary>Enter 确认片段的模态窗口：预览范围、自动文件名、标签多选/搜索/预设、重叠提示。</summary>
public sealed class ClipConfirmViewModel : ObservableObject
{
    private readonly VideoItem _video;
    private readonly long _inMs;
    private readonly long _outMs;
    private readonly int _number;
    private readonly AppSettings _settings;
    private readonly List<TagChipViewModel> _allChips = new();
    private readonly List<string> _lastSelectedIds;
    private readonly List<PresetOption> _presets = new();
    private string _tagSearch = "";
    private int _selectedPresetIndex;
    private bool _rememberSelection = true;
    private bool _suppressPresetApply;

    public ObservableCollection<TagChipViewModel> VisibleTags { get; } = new();
    public ObservableCollection<PresetOption> Presets { get; } = new();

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

    public event Action<bool>? CloseRequested;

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
        long durationMs)
    {
        _video = video;
        _inMs = inMs;
        _outMs = outMs;
        _number = clipNumber;
        _settings = settings;

        if (plan.Snapped)
        {
            KeyframeNote = $"起止点未落在关键帧上：流复制（Stream Copy）会向外对齐到最近的关键帧，实际导出约 " +
                           $"{TimeFormatter.Format(plan.ActualStartMs)} – {TimeFormatter.Format(plan.ActualEndMs)}" +
                           $"（{TimeFormatter.FormatDurationText(plan.ActualDurationMs)}）。不会重新编码，也不会假装帧精确。";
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
            ? "与已有片段 " + string.Join("、", overlaps.Select(c => $"#{c.Number:000}")) + " 重叠（允许创建，但导出内容会重复）。"
            : "";

        // 初始选中：优先“上次选择”，否则默认预设
        var tagIds = new HashSet<string>(allTags.Select(t => t.Id));
        _lastSelectedIds = settings.LastSelectedTagIds.Where(tagIds.Contains).ToList();
        var initial = new HashSet<string>(_lastSelectedIds);
        if (initial.Count == 0 && !string.IsNullOrWhiteSpace(settings.DefaultTagPresetId))
        {
            var def = presets.FirstOrDefault(p => p.Id == settings.DefaultTagPresetId);
            if (def is not null) initial.UnionWith(def.TagIds.Where(tagIds.Contains));
        }

        foreach (var tag in allTags.OrderBy(t => t.SortOrder).ThenBy(t => t.Name))
        {
            _allChips.Add(new TagChipViewModel(tag, initial.Contains(tag.Id), OnChipChanged));
        }

        _presets.Add(new PresetOption { PresetId = null, Name = "手动选择（不套用预设）" });
        foreach (var p in presets.OrderBy(p => p.SortOrder))
            _presets.Add(new PresetOption { PresetId = p.Id, Name = p.Name, TagIds = p.TagIds.ToList() });
        foreach (var p in _presets) Presets.Add(p);

        ConfirmCommand = new RelayCommand(() => CloseRequested?.Invoke(true));
        CancelCommand = new RelayCommand(() => CloseRequested?.Invoke(false));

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

    public string NoTagsHint => _allChips.Count == 0
        ? "还没有标签：可先到「标签管理」里添加，或者直接确认（文件名只含视频名和编号）。"
        : "";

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
    }
}
