using System.Collections.ObjectModel;
using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.App.Services;
using QuickCut.Core.Abstractions;
using QuickCut.Core.Models;
using QuickCut.Core.Services;

namespace QuickCut.App.ViewModels;

public sealed class ColorOption
{
    public string Hex { get; init; } = "#8B5CF6";
    public Brush Brush { get; init; } = Brushes.Gray;
    public override string ToString() => Hex;
}

public sealed class TagItemViewModel
{
    public TagDefinition Tag { get; }
    public string Id => Tag.Id;
    public string Name => Tag.Name;
    public string ColorHex => Tag.ColorHex;
    public Brush Brush => BrushHelper.FromHex(Tag.ColorHex);
    public bool IncludeInFileName => Tag.IncludeInFileName;
    public int UsageCount { get; }
    public TagItemViewModel(TagDefinition tag, int usageCount)
    {
        Tag = tag;
        UsageCount = usageCount;
    }
    public string SubText => (Tag.IncludeInFileName ? "参与命名" : "不参与命名") + (UsageCount > 0 ? $" · {UsageCount} 个片段在用" : "");
}

public sealed class PresetItemViewModel
{
    public TagPreset Preset { get; }
    public string Name => Preset.Name;
    public string Summary { get; }
    public PresetItemViewModel(TagPreset preset, string summary)
    {
        Preset = preset;
        Summary = summary;
    }
}

/// <summary>标签管理：增删改、颜色、排序、是否参与命名；以及标签预设的保存/删除。</summary>
public sealed class TagManagerViewModel : ObservableObject
{
    private readonly IQuickCutRepository _repo;
    private readonly IDialogService _dialogs;

    private List<TagDefinition> _tags = new();
    private List<TagPreset> _presets = new();
    private Dictionary<string, int> _usage = new();
    private readonly HashSet<string> _presetSelectedIds = new();
    private string? _editingPresetId;
    private bool _suppressColorSync;
    private bool _suppressPresetApply;

    public ObservableCollection<TagItemViewModel> Tags { get; } = new();
    public ObservableCollection<PresetItemViewModel> Presets { get; } = new();
    public ObservableCollection<ColorOption> Palette { get; } = new();
    public ObservableCollection<TagChipViewModel> PresetChips { get; } = new();
    public ObservableCollection<ColorOption> NewTagPalette => Palette;

    private TagItemViewModel? _selectedTag;
    private string _editName = "";
    private string _editColorHex = "#8B5CF6";
    private ColorOption? _editColor;
    private bool _editIncludeInFileName = true;
    private string _newTagName = "";
    private ColorOption? _newTagColor;
    private bool _newTagIncludeInFileName = true;
    private PresetItemViewModel? _selectedPreset;
    private string _presetName = "";
    private string _statusMessage = "";
    private bool _statusIsError;

    public string EditName { get => _editName; set => SetProperty(ref _editName, value ?? ""); }
    public bool EditIncludeInFileName { get => _editIncludeInFileName; set => SetProperty(ref _editIncludeInFileName, value); }
    public string NewTagName { get => _newTagName; set => SetProperty(ref _newTagName, value ?? ""); }
    public bool NewTagIncludeInFileName { get => _newTagIncludeInFileName; set => SetProperty(ref _newTagIncludeInFileName, value); }
    public bool NewTagColorUnder => true;
    public string PresetName { get => _presetName; set { if (SetProperty(ref _presetName, value ?? "")) OnPropertyChanged(nameof(PresetEditorTitle)); } }

    public string PresetEditorTitle => _editingPresetId is null ? "新建预设" : "编辑所选预设";

    public TagItemViewModel? SelectedTag
    {
        get => _selectedTag;
        set
        {
            if (!SetProperty(ref _selectedTag, value)) return;
            LoadEditorFromSelected();
            CommandManagerRequery();
        }
    }

    public ColorOption? EditColor
    {
        get => _editColor;
        set
        {
            if (!SetProperty(ref _editColor, value)) return;
            if (_suppressColorSync || value is null) return;
            EditColorHex = value.Hex;
        }
    }

    public string EditColorHex
    {
        get => _editColorHex;
        set
        {
            if (!SetProperty(ref _editColorHex, value ?? "")) return;
            if (_suppressColorSync) return;
            _suppressColorSync = true;
            EditColor = Palette.FirstOrDefault(p => string.Equals(p.Hex, _editColorHex, StringComparison.OrdinalIgnoreCase));
            _suppressColorSync = false;
        }
    }

    public ColorOption? NewTagColor
    {
        get => _newTagColor;
        set => SetProperty(ref _newTagColor, value);
    }

    public PresetItemViewModel? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!SetProperty(ref _selectedPreset, value)) return;
            if (_suppressPresetApply) return;
            var tagIds = new HashSet<string>(_tags.Select(t => t.Id));
            if (value is null)
            {
                _editingPresetId = null;
                PresetName = "";
                _presetSelectedIds.Clear();
            }
            else
            {
                _editingPresetId = value.Preset.Id;
                PresetName = value.Preset.Name;
                _presetSelectedIds.Clear();
                foreach (var id in value.Preset.TagIds)
                    if (tagIds.Contains(id)) _presetSelectedIds.Add(id);
            }
            RebuildPresetChips();
            OnPropertyChanged(nameof(PresetEditorTitle));
            CommandManagerRequery();
        }
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set { if (SetProperty(ref _statusMessage, value)) OnPropertyChanged(nameof(HasStatusMessage)); }
    }
    public bool HasStatusMessage => !string.IsNullOrEmpty(_statusMessage);
    public bool StatusIsError { get => _statusIsError; private set => SetProperty(ref _statusIsError, value); }

    public string UsageSummary
    {
        get
        {
            if (_selectedTag is null) return "在左侧选择一个标签即可编辑；也可以直接新增标签。";
            int used = _usage.TryGetValue(_selectedTag.Id, out var n) ? n : 0;
            return used > 0 ? $"该标签已被 {used} 个片段使用；改名后，已生成的输出文件名不会追溯修改。" : "该标签尚未被任何片段使用。";
        }
    }

    public string PresetChipSummary
    {
        get
        {
            int c = _presetSelectedIds.Count;
            return c == 0 ? "未选择任何标签" : $"预设包含 {c} 个标签";
        }
    }

    public System.Windows.Input.ICommand AddTagCommand { get; }
    public System.Windows.Input.ICommand SaveEditCommand { get; }
    public System.Windows.Input.ICommand DeleteTagCommand { get; }
    public System.Windows.Input.ICommand MoveUpCommand { get; }
    public System.Windows.Input.ICommand MoveDownCommand { get; }
    public System.Windows.Input.ICommand NewPresetCommand { get; }
    public System.Windows.Input.ICommand SavePresetCommand { get; }
    public System.Windows.Input.ICommand DeletePresetCommand { get; }
    public System.Windows.Input.ICommand CloseCommand { get; }

    public event Action<bool>? CloseRequested;

    public TagManagerViewModel(IQuickCutRepository repo, IDialogService dialogs)
    {
        _repo = repo;
        _dialogs = dialogs;
        foreach (var hex in DefaultData.TagPalette)
            Palette.Add(new ColorOption { Hex = hex, Brush = BrushHelper.FromHex(hex) });
        _newTagColor = Palette[0];

        AddTagCommand = new AsyncRelayCommand(AddTagAsync, onError: OnError);
        SaveEditCommand = new AsyncRelayCommand(SaveEditAsync, () => _selectedTag is not null, OnError);
        DeleteTagCommand = new AsyncRelayCommand(DeleteTagAsync, () => _selectedTag is not null, OnError);
        MoveUpCommand = new AsyncRelayCommand(() => MoveAsync(-1), () => _selectedTag is not null && Tags.IndexOf(_selectedTag) > 0, OnError);
        MoveDownCommand = new AsyncRelayCommand(() => MoveAsync(1), () => _selectedTag is not null && Tags.IndexOf(_selectedTag) >= 0 && Tags.IndexOf(_selectedTag) < Tags.Count - 1, OnError);
        NewPresetCommand = new RelayCommand(StartNewPreset);
        SavePresetCommand = new AsyncRelayCommand(SavePresetAsync, onError: OnError);
        DeletePresetCommand = new AsyncRelayCommand(DeletePresetAsync, () => _selectedPreset is not null, OnError);
        CloseCommand = new RelayCommand(() => CloseRequested?.Invoke(true));
    }

    private static void CommandManagerRequery() => System.Windows.Input.CommandManager.InvalidateRequerySuggested();

    private void OnError(Exception ex)
    {
        Serilog.Log.Error(ex, "标签管理操作失败");
        SetStatus("操作失败：" + ex.Message, true);
    }

    private void SetStatus(string message, bool isError)
    {
        StatusIsError = isError;
        StatusMessage = message;
    }

    public async Task LoadAsync()
    {
        await ReloadAsync(null, null);
    }

    private async Task ReloadAsync(string? selectTagId, string? selectPresetId)
    {
        _tags = (await _repo.GetTagsAsync()).OrderBy(t => t.SortOrder).ThenBy(t => t.Name).ToList();
        _presets = (await _repo.GetPresetsAsync()).OrderBy(p => p.SortOrder).ToList();
        var clips = await _repo.GetAllClipsAsync();
        _usage = clips.SelectMany(c => c.Tags).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.Count());

        var tagIds = new HashSet<string>(_tags.Select(t => t.Id));
        _presetSelectedIds.RemoveWhere(id => !tagIds.Contains(id));
        if (selectTagId is null && _selectedTag is not null) selectTagId = _selectedTag.Id;
        if (selectPresetId is null && _editingPresetId is not null) selectPresetId = _editingPresetId;

        Tags.Clear();
        foreach (var t in _tags) Tags.Add(new TagItemViewModel(t, _usage.TryGetValue(t.Id, out var n) ? n : 0));

        var presetList = _presets
            .Select(p => new PresetItemViewModel(p, BuildPresetSummary(p)))
            .ToList();
        Presets.Clear();
        foreach (var p in presetList) Presets.Add(p);

        _suppressPresetApply = true;
        if (selectPresetId is not null && Presets.FirstOrDefault(p => p.Preset.Id == selectPresetId) is { } matchPreset)
        {
            SelectedPreset = matchPreset;
        }
        else
        {
            _selectedPreset = null;
            OnPropertyChanged(nameof(SelectedPreset));
        }
        _suppressPresetApply = false;

        if (selectTagId is not null && Tags.FirstOrDefault(t => t.Tag.Id == selectTagId) is { } matchTag)
        {
            SelectedTag = matchTag;
        }
        else
        {
            _selectedTag = null;
            OnPropertyChanged(nameof(SelectedTag));
            LoadEditorFromSelected();
        }
        RebuildPresetChips();
        CommandManagerRequery();
    }

    private string BuildPresetSummary(TagPreset preset)
    {
        var names = preset.TagIds
            .Select(id => _tags.FirstOrDefault(t => t.Id == id)?.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();
        return names.Count == 0 ? "（空预设）" : string.Join(" + ", names);
    }

    private void LoadEditorFromSelected()
    {
        _suppressColorSync = true;
        if (_selectedTag is not null)
        {
            EditName = _selectedTag.Name;
            EditColorHex = _selectedTag.ColorHex;
            EditColor = Palette.FirstOrDefault(p => string.Equals(p.Hex, _selectedTag.ColorHex, StringComparison.OrdinalIgnoreCase));
            EditIncludeInFileName = _selectedTag.IncludeInFileName;
        }
        else
        {
            EditName = "";
            EditColorHex = "#8B5CF6";
            EditColor = Palette[0];
            EditIncludeInFileName = true;
        }
        _suppressColorSync = false;
        OnPropertyChanged(nameof(UsageSummary));
    }

    private void RebuildPresetChips()
    {
        PresetChips.Clear();
        foreach (var tag in _tags.OrderBy(t => t.SortOrder).ThenBy(t => t.Name))
        {
            var chip = new TagChipViewModel(tag, _presetSelectedIds.Contains(tag.Id), OnPresetChipToggled);
            PresetChips.Add(chip);
        }
        OnPropertyChanged(nameof(PresetChipSummary));
    }

    private void OnPresetChipToggled()
    {
        // 由 chip 自己的 IsSelected 变化驱动，这里只同步集合并刷新摘要
        var selected = PresetChips.Where(c => c.IsSelected).Select(c => c.Id);
        _presetSelectedIds.Clear();
        foreach (var id in selected) _presetSelectedIds.Add(id);
        OnPropertyChanged(nameof(PresetChipSummary));
    }

    private string? ValidateColor(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            return null;
        }
        catch
        {
            return "颜色不是合法的十六进制色值（例如 #8B5CF6）。";
        }
    }

    private async Task AddTagAsync()
    {
        var name = (NewTagName ?? "").Trim();
        if (name.Length == 0) { SetStatus("请输入新标签的名称。", true); return; }
        if (name.Length > 24) { SetStatus("标签名称过长（最多 24 个字符）。", true); return; }
        if (_tags.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"已存在同名标签「{name}」。", true);
            return;
        }
        var color = NewTagColor?.Hex ?? DefaultData.TagPalette[0];
        var tag = new TagDefinition
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            ColorHex = color,
            IncludeInFileName = NewTagIncludeInFileName,
            SortOrder = _tags.Count == 0 ? 0 : _tags.Max(t => t.SortOrder) + 1
        };
        await _repo.AddTagAsync(tag);
        NewTagName = "";
        await ReloadAsync(tag.Id, _editingPresetId);
        SetStatus($"已添加标签「{name}」。", false);
    }

    private async Task SaveEditAsync()
    {
        if (_selectedTag is null) return;
        var name = (EditName ?? "").Trim();
        if (name.Length == 0) { SetStatus("标签名称不能为空。", true); return; }
        if (name.Length > 24) { SetStatus("标签名称过长（最多 24 个字符）。", true); return; }
        if (_tags.Any(t => t.Id != _selectedTag.Id && string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"已存在同名标签「{name}」。", true);
            return;
        }
        var colorErr = ValidateColor(EditColorHex);
        if (colorErr is not null) { SetStatus(colorErr, true); return; }

        var tag = _selectedTag.Tag;
        tag.Name = name;
        tag.ColorHex = EditColorHex.ToUpperInvariant();
        tag.IncludeInFileName = EditIncludeInFileName;
        await _repo.UpdateTagAsync(tag);
        await ReloadAsync(tag.Id, _editingPresetId);
        SetStatus($"已保存标签「{name}」。", false);
    }

    private async Task DeleteTagAsync()
    {
        if (_selectedTag is null) return;
        var tag = _selectedTag.Tag;
        int used = _usage.TryGetValue(tag.Id, out var n) ? n : 0;
        string message = used > 0
            ? $"标签「{tag.Name}」正被 {used} 个片段使用。\n\n删除后这些片段会移除该标签（已生成的输出文件名不会改变）。确定删除吗？"
            : $"确定删除标签「{tag.Name}」吗？";
        if (!_dialogs.Confirm("删除标签", message, "删除", "取消", danger: true)) return;

        await _repo.DeleteTagAsync(tag.Id);
        // 清理预设中对它的引用
        foreach (var preset in _presets.Where(p => p.TagIds.Contains(tag.Id)))
        {
            preset.TagIds.Remove(tag.Id);
            await _repo.SavePresetAsync(preset);
        }
        if (_editingPresetId == tag.Id) _editingPresetId = null;
        _presetSelectedIds.Remove(tag.Id);
        await ReloadAsync(null, _editingPresetId);
        SetStatus($"已删除标签「{tag.Name}」。", false);
    }

    private async Task MoveAsync(int direction)
    {
        if (_selectedTag is null) return;
        int index = Tags.IndexOf(_selectedTag);
        int target = index + direction;
        if (index < 0 || target < 0 || target >= Tags.Count) return;
        var ordered = Tags.Select(t => t.Tag).ToList();
        (ordered[index], ordered[target]) = (ordered[target], ordered[index]);
        for (int i = 0; i < ordered.Count; i++) ordered[i].SortOrder = i;
        await _repo.SaveTagOrderAsync(ordered);
        await ReloadAsync(_selectedTag.Tag.Id, _editingPresetId);
        SetStatus($"已调整「{_selectedTag?.Name}」的排序。", false);
    }

    private void StartNewPreset()
    {
        _editingPresetId = null;
        _presetSelectedIds.Clear();
        _suppressPresetApply = true;
        SelectedPreset = null;
        _suppressPresetApply = false;
        PresetName = "";
        RebuildPresetChips();
        OnPropertyChanged(nameof(PresetEditorTitle));
        CommandManagerRequery();
    }

    private async Task SavePresetAsync()
    {
        var name = (PresetName ?? "").Trim();
        if (name.Length == 0) { SetStatus("请输入预设名称。", true); return; }
        if (_presets.Any(p => p.Id != _editingPresetId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            SetStatus($"已存在同名预设「{name}」。", true);
            return;
        }
        var ids = _tags.Where(t => _presetSelectedIds.Contains(t.Id)).OrderBy(t => t.SortOrder).Select(t => t.Id).ToList();
        if (ids.Count == 0) { SetStatus("请至少为预设选择 1 个标签。", true); return; }

        var existing = _editingPresetId is null ? null : _presets.FirstOrDefault(p => p.Id == _editingPresetId);
        var preset = existing ?? new TagPreset
        {
            Id = Guid.NewGuid().ToString("N"),
            SortOrder = _presets.Count == 0 ? 0 : _presets.Max(p => p.SortOrder) + 1
        };
        preset.Name = name;
        preset.TagIds = ids;
        await _repo.SavePresetAsync(preset);
        _editingPresetId = preset.Id;
        await ReloadAsync(_selectedTag?.Tag.Id, preset.Id);
        SetStatus($"已保存预设「{name}」（{ids.Count} 个标签）。", false);
    }

    private async Task DeletePresetAsync()
    {
        if (_selectedPreset is null) return;
        var preset = _selectedPreset.Preset;
        if (!_dialogs.Confirm("删除预设", $"确定删除预设「{preset.Name}」吗？\n\n标签本身不会被删除。", "删除", "取消", danger: true)) return;
        await _repo.DeletePresetAsync(preset.Id);
        if (_editingPresetId == preset.Id) _editingPresetId = null;
        _suppressPresetApply = true;
        _selectedPreset = null;
        OnPropertyChanged(nameof(SelectedPreset));
        _suppressPresetApply = false;
        _presetSelectedIds.Clear();
        PresetName = "";
        await ReloadAsync(_selectedTag?.Tag.Id, null);
        OnPropertyChanged(nameof(PresetEditorTitle));
        SetStatus($"已删除预设「{preset.Name}」。", false);
    }
}
