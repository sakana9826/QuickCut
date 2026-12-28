namespace QuickCut.Core.Models;

public sealed class TagDefinition
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string ColorHex { get; set; } = "#8B5CF6";
    public int SortOrder { get; set; }
    public bool IncludeInFileName { get; set; } = true;
}

public sealed class TagPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public List<string> TagIds { get; set; } = new();
    public int SortOrder { get; set; }
}
