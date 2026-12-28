using System.Windows;
using QuickCut.Core.Models;

namespace QuickCut.App.Services;

/// <summary>运行时切换主题：替换 App 资源中的主题配色字典（控件样式全部使用 DynamicResource）。</summary>
public static class ThemeManager
{
    public static event EventHandler? Changed;
    public static string Current { get; private set; } = ThemeNames.Dark;

    public static void Apply(string? theme)
    {
        var normalized = ThemeNames.Normalize(theme);
        var app = Application.Current;
        if (app is null) return;
        try
        {
            var dict = new ResourceDictionary
            {
                Source = new Uri($"Themes/{normalized}.xaml", UriKind.Relative)
            };
            var merged = app.Resources.MergedDictionaries;
            int index = -1;
            for (int i = 0; i < merged.Count; i++)
            {
                var src = merged[i].Source?.OriginalString ?? "";
                if (src.Contains("Themes/Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                    src.Contains("Themes/Midnight.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }
            if (index >= 0) merged[index] = dict;
            else merged.Add(dict);
            Current = normalized;
            Changed?.Invoke(null, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "切换主题失败 {Theme}", normalized);
        }
    }
}
