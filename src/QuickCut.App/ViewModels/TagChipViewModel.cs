using System.Windows.Media;
using QuickCut.App.Infrastructure;
using QuickCut.Core.Models;

namespace QuickCut.App.ViewModels;

/// <summary>标签选择胶囊（确认片段窗口 / 标签管理里的预设编辑共用）。</summary>
public sealed class TagChipViewModel : ObservableObject
{
    private readonly Action? _onSelectionChanged;
    private bool _isSelected;

    public TagDefinition Tag { get; }
    public string Id => Tag.Id;
    public string Name => Tag.Name;
    public string ColorHex => Tag.ColorHex;
    public Brush ColorBrush { get; }
    public bool IncludeInFileName => Tag.IncludeInFileName;
    public string NameHint => Tag.IncludeInFileName ? "「" + Tag.Name + "」会加入文件名" : "「" + Tag.Name + "」不参与命名";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value)) return;
            _onSelectionChanged?.Invoke();
        }
    }

    public TagChipViewModel(TagDefinition tag, bool selected = false, Action? onSelectionChanged = null)
    {
        Tag = tag;
        _onSelectionChanged = onSelectionChanged;
        _isSelected = selected;
        ColorBrush = BrushHelper.FromHex(tag.ColorHex);
    }

    /// <summary>不触发回调的静默设置（用于按预设/上次选择批量套用）。</summary>
    public void SetSelectedSilently(bool value)
    {
        if (_isSelected == value) return;
        _isSelected = value;
        OnPropertyChanged(nameof(IsSelected));
    }
}

/// <summary>片段卡片上的小标签徽章。</summary>
public sealed class TagBadge
{
    public string Name { get; }
    public Brush Brush { get; }
    public TagBadge(string name, string colorHex)
    {
        Name = name;
        Brush = BrushHelper.FromHex(colorHex);
    }
}
