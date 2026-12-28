using System.Text;

namespace QuickCut.Core.Services;

public sealed record ClipFileNameResult(string FileName, string OriginalFileName, bool ConflictResolved, int SuffixNumber);

/// <summary>片段文件名生成、非法字符过滤与冲突消解。</summary>
public static class FileNameService
{
    public const int MaxStemLength = 160;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>过滤 Windows 文件名非法字符、控制字符、首尾空格与点，并规避保留设备名。</summary>
    public static string SanitizeComponent(string? value, string fallback = "未命名")
    {
        if (string.IsNullOrEmpty(value)) return fallback;

        var sb = new StringBuilder(value.Length);
        bool lastWasSpace = false;
        foreach (char c in value)
        {
            if (c < 32 || c == 127) continue;
            if (c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*') continue;

            if (char.IsWhiteSpace(c))
            {
                if (!lastWasSpace && sb.Length > 0) sb.Append(' ');
                lastWasSpace = true;
            }
            else
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0) return fallback;

        // Windows 将 “CON.txt” 这类名字也视为保留设备名
        int dot = cleaned.IndexOf('.');
        string head = dot >= 0 ? cleaned[..dot].TrimEnd() : cleaned;
        if (ReservedNames.Contains(head)) cleaned = "_" + cleaned;

        return cleaned;
    }

    public static string SanitizeOptionalTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return SanitizeComponent(value, "");
    }

    public static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "";
        var ext = extension.Trim();
        if (!ext.StartsWith('.')) ext = "." + ext;
        return ext.ToLowerInvariant();
    }

    public static string BuildClipFileName(
        string sourceBaseName,
        IEnumerable<string> includedTagNames,
        int number,
        string extension,
        int? conflictSuffix = null)
    {
        if (number < 1) number = 1;
        var ext = NormalizeExtension(extension);
        var basePart = SanitizeComponent(sourceBaseName, "视频");
        var tagParts = includedTagNames
            .Select(SanitizeOptionalTag)
            .Where(t => t.Length > 0)
            .ToList();

        var numberPart = number.ToString("D3");
        var suffixPart = conflictSuffix is > 1 ? $"_{conflictSuffix}" : "";
        var tail = string.Concat(tagParts.Select(t => "_" + t)) + "_" + numberPart + suffixPart;

        int maxBaseLength = MaxStemLength - tail.Length;
        if (maxBaseLength < 1) maxBaseLength = 1;
        if (basePart.Length > maxBaseLength)
        {
            basePart = basePart[..maxBaseLength].TrimEnd('.', ' ');
            if (basePart.Length == 0) basePart = "视频";
        }

        var stem = basePart + tail;
        if (stem.Length > 240) stem = stem[..240].TrimEnd('_', ' ', '.');
        if (stem.Length == 0) stem = "视频_" + numberPart;
        return stem + ext;
    }

    public static string WithSuffix(string fileName, int suffix)
    {
        var ext = Path.GetExtension(fileName);
        var stem = fileName[..^ext.Length];
        return $"{stem}_{suffix}{ext}";
    }

    /// <summary>
    /// 生成不冲突的片段文件名：先尝试规则名称；若 isTaken 判定冲突，则依次追加 _2、_3…
    /// </summary>
    public static ClipFileNameResult ResolveUniqueClipName(
        string sourceBaseName,
        IEnumerable<string> includedTagNames,
        int number,
        string extension,
        Func<string, bool> isTaken)
    {
        var desired = BuildClipFileName(sourceBaseName, includedTagNames, number, extension);
        if (!isTaken(desired))
            return new(desired, desired, false, 1);

        for (int suffix = 2; suffix <= 9999; suffix++)
        {
            var candidate = BuildClipFileName(sourceBaseName, includedTagNames, number, extension, suffix);
            if (!isTaken(candidate))
                return new(candidate, desired, true, suffix);
        }

        throw new IOException($"无法为 {desired} 生成不冲突的文件名（已尝试 9998 个后缀）。");
    }

    public static bool IsTaken(string outputDirectory, string fileName, IEnumerable<string>? otherReservedNames = null)
    {
        if (otherReservedNames is not null)
        {
            foreach (var name in otherReservedNames)
            {
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        if (string.IsNullOrWhiteSpace(outputDirectory)) return false;
        var path = Path.Combine(outputDirectory, fileName);
        return File.Exists(path) || Directory.Exists(path);
    }
}
