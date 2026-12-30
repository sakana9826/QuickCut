using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using QuickCut.Core.Models;

namespace QuickCut.App.Infrastructure;

public static class BrushHelper
{
    public static Brush FromHex(string? hex, string fallback = "#94A3B8")
    {
        try
        {
            var color = (Color)ColorConverter.ConvertFromString(string.IsNullOrWhiteSpace(hex) ? fallback : hex)!;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
        catch
        {
            var brush = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            brush.Freeze();
            return brush;
        }
    }

    public static Brush Resource(string key, string fallbackHex)
    {
        if (Application.Current?.TryFindResource(key) is Brush b) return b;
        return FromHex(fallbackHex);
    }

    public static Brush ForClipStatus(ClipExportStatus status) => status switch
    {
        ClipExportStatus.Exported => Resource("SuccessBrush", "#4ADE80"),
        ClipExportStatus.Failed => Resource("DangerBrush", "#F87171"),
        ClipExportStatus.Exporting => Resource("InfoBrush", "#38BDF8"),
        ClipExportStatus.Cancelled => Resource("WarningBrush", "#FBBF24"),
        _ => Resource("TextSecondaryBrush", "#ADA9C2")
    };

    /// <summary>首页任务状态颜色：等待/暂停=警示黄，运行中=信息蓝，失败=红，完成=绿，放弃=灰。</summary>
    public static Brush ForTaskStatus(ProjectTaskStatus status) => status switch
    {
        ProjectTaskStatus.Completed => Resource("SuccessBrush", "#4ADE80"),
        ProjectTaskStatus.DownloadFailed or ProjectTaskStatus.ExportFailed => Resource("DangerBrush", "#F87171"),
        ProjectTaskStatus.Downloading or ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting or ProjectTaskStatus.DownloadCompleted => Resource("InfoBrush", "#38BDF8"),
        ProjectTaskStatus.Waiting or ProjectTaskStatus.WaitingExport or ProjectTaskStatus.Paused => Resource("WarningBrush", "#FBBF24"),
        ProjectTaskStatus.Abandoned => Resource("TextMutedBrush", "#7A7690"),
        _ => Resource("TextSecondaryBrush", "#ADA9C2")
    };

    public static Brush ForTaskStatusSoft(ProjectTaskStatus status) => status switch
    {
        ProjectTaskStatus.Completed => Resource("SuccessSoftBrush", "#143024"),
        ProjectTaskStatus.DownloadFailed or ProjectTaskStatus.ExportFailed => Resource("DangerSoftBrush", "#3A1C22"),
        ProjectTaskStatus.Downloading or ProjectTaskStatus.Cutting or ProjectTaskStatus.Exporting or ProjectTaskStatus.DownloadCompleted => Resource("InfoSoftBrush", "#122B3A"),
        ProjectTaskStatus.Waiting or ProjectTaskStatus.WaitingExport or ProjectTaskStatus.Paused => Resource("WarningSoftBrush", "#372B12"),
        _ => Resource("Surface2Brush", "#1C1C29")
    };

    public static Brush ForClipStatusSoft(ClipExportStatus status) => status switch
    {
        ClipExportStatus.Exported => Resource("SuccessSoftBrush", "#143024"),
        ClipExportStatus.Failed => Resource("DangerSoftBrush", "#3A1C22"),
        ClipExportStatus.Exporting => Resource("InfoSoftBrush", "#122B3A"),
        ClipExportStatus.Cancelled => Resource("WarningSoftBrush", "#372B12"),
        _ => Resource("Surface2Brush", "#1C1C29")
    };

    public static Brush ForVideoStatus(VideoStatus status) => status switch
    {
        VideoStatus.Completed => Resource("SuccessBrush", "#4ADE80"),
        VideoStatus.CompletedWithErrors => Resource("WarningBrush", "#FBBF24"),
        VideoStatus.InProgress => Resource("AccentHoverBrush", "#9E7DFA"),
        _ => Resource("TextMutedBrush", "#7A768F")
    };
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool flag = value is bool b && b;
        if (Invert) flag = !flag;
        return flag ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => Invert ? value is not Visibility.Visible : value is Visibility.Visible;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

/// <summary>null 或空白字符串 → Collapsed；Invert=true 时反过来（用于显示空状态）。</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool empty = value is null || (value is string s && string.IsNullOrWhiteSpace(s));
        if (Invert) empty = !empty;
        return empty ? Visibility.Collapsed : Visibility.Visible;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>int == 0 → Visible（配合 Invert 则是 &gt;0 时 Visible）。</summary>
public sealed class ZeroToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool zero = value is int i && i == 0;
        if (Invert) zero = !zero;
        return zero ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class IntGreaterThanZeroConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is int i && i > 0;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ClipStatusTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ClipExportStatus s ? s.ToDisplayText() : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class ClipStatusBrushConverter : IValueConverter
{
    public bool Soft { get; set; }
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ClipExportStatus s ? (Soft ? BrushHelper.ForClipStatusSoft(s) : BrushHelper.ForClipStatus(s)) : BrushHelper.ForClipStatus(ClipExportStatus.NotExported);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class VideoStatusBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is VideoStatus s ? BrushHelper.ForVideoStatus(s) : BrushHelper.ForVideoStatus(VideoStatus.Pending);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class VideoStatusTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is VideoStatus s ? s.ToDisplayText() : "";
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => BrushHelper.FromHex(value as string);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
