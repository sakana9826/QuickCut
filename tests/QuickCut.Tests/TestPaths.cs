namespace QuickCut.Tests;

public static class TestPaths
{
    public static string Root { get; } = FindRoot();
    public static string MediaDir => Path.Combine(Root, "testdata", "media");
    public static string LongDir => Path.Combine(Root, "testdata", "long");
    public static string BadDir => Path.Combine(Root, "testdata", "bad");
    public static string TmpRoot => Path.Combine(Root, "testdata", "tmp");

    public static string Media(string fileName) => Path.Combine(MediaDir, fileName);
    public static string LongMedia(string fileName) => Path.Combine(LongDir, fileName);
    public static string BadMedia(string fileName) => Path.Combine(BadDir, fileName);

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "QuickCut.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根目录（QuickCut.sln）");
    }
}
