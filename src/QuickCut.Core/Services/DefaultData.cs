using QuickCut.Core.Models;

namespace QuickCut.Core.Services;

public static class DefaultData
{
    /// <summary>首次启动时写入的默认标签（按展示顺序）。</summary>
    public static IReadOnlyList<TagDefinition> CreateDefaultTags()
    {
        var tags = new List<TagDefinition>
        {
            new() { Name = "Aload", ColorHex = "#8B5CF6" },
            new() { Name = "Bload", ColorHex = "#38BDF8" },
            new() { Name = "风景", ColorHex = "#34D399" },
            new() { Name = "室内", ColorHex = "#F59E0B" },
            new() { Name = "室外", ColorHex = "#2DD4BF" },
            new() { Name = "夜景", ColorHex = "#6366F1" },
            new() { Name = "白天", ColorHex = "#FBBF24" },
            new() { Name = "活动", ColorHex = "#F472B6" },
            new() { Name = "美食", ColorHex = "#FB7185" },
            new() { Name = "人物", ColorHex = "#C084FC" },
            new() { Name = "其他", ColorHex = "#94A3B8" }
        };
        for (int i = 0; i < tags.Count; i++) tags[i].SortOrder = i;
        return tags;
    }

    public static IReadOnlyList<string> TagPalette { get; } = new[]
    {
        "#8B5CF6", "#6366F1", "#38BDF8", "#2DD4BF", "#34D399", "#A3E635",
        "#FBBF24", "#F59E0B", "#FB923C", "#FB7185", "#F472B6", "#C084FC", "#94A3B8"
    };
}
