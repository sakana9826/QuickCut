namespace QuickCut.Core.Services;

public sealed record DirectoryPairValidation(bool IsValid, string Message);

public static class PathSafety
{
    public static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var trimmed = path.Trim().Trim('"');
        if (trimmed.Length == 0) return "";
        try
        {
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return root;
            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return trimmed;
        }
    }

    public static bool AreSameDirectory(string? a, string? b)
    {
        var na = NormalizeDirectory(a ?? "");
        var nb = NormalizeDirectory(b ?? "");
        if (na.Length == 0 || nb.Length == 0) return false;
        return string.Equals(na, nb, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>candidate 是否位于 parent 内部（不含相等）。</summary>
    public static bool IsSubdirectory(string candidate, string parent)
    {
        var c = NormalizeDirectory(candidate);
        var p = NormalizeDirectory(parent);
        if (c.Length == 0 || p.Length == 0) return false;
        var prefix = p.EndsWith(Path.DirectorySeparatorChar) ? p : p + Path.DirectorySeparatorChar;
        return c.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>输入/输出文件夹安全性检查：输出不得等于输入，也不得位于输入内部。</summary>
    public static DirectoryPairValidation ValidateInputOutput(string? inputDirectory, string? outputDirectory)
    {
        var input = NormalizeDirectory(inputDirectory ?? "");
        var output = NormalizeDirectory(outputDirectory ?? "");
        if (input.Length == 0) return new(false, "请先选择输入文件夹。");
        if (output.Length == 0) return new(false, "请先选择输出文件夹。");
        if (AreSameDirectory(input, output))
            return new(false, "输出文件夹不能与输入文件夹相同，否则会覆盖或污染原视频。");
        if (IsSubdirectory(output, input))
            return new(false, "输出文件夹不能放在输入文件夹内部，否则导出的片段可能被再次扫描。");
        return new(true, "");
    }
}
