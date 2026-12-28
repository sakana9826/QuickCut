using QuickCut.Core.Services;

namespace QuickCut.Core.Services;

public sealed class VideoScanner
{
    public static readonly string[] SupportedExtensions = { ".mp4", ".mov", ".mkv", ".avi" };

    private static readonly HashSet<string> ExtensionSet =
        new(SupportedExtensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsSupportedVideo(string path) => ExtensionSet.Contains(Path.GetExtension(path));

    /// <summary>
    /// 扫描输入目录中的视频文件。默认不递归；使用自然排序（1, 2, 10）。
    /// </summary>
    public IReadOnlyList<string> Scan(string directory, bool recursive)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("输入文件夹不能为空。", nameof(directory));
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"输入文件夹不存在：{directory}");

        var root = PathSafety.NormalizeDirectory(directory);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false
        };

        var files = new List<(string FullPath, string RelativePath, string FileName)>();
        foreach (var file in Directory.EnumerateFiles(root, "*", options))
        {
            if (!IsSupportedVideo(file)) continue;
            var relative = Path.GetRelativePath(root, file);
            files.Add((file, relative, Path.GetFileName(file)));
        }

        return files
            .OrderBy(f => f.RelativePath, NaturalStringComparer.Instance)
            .ThenBy(f => f.RelativePath, StringComparer.Ordinal)
            .Select(f => f.FullPath)
            .ToList();
    }
}
