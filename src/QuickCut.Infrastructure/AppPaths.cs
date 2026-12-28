namespace QuickCut.Infrastructure;

public sealed class AppPaths
{
    public string RootDirectory { get; }
    public string DatabasePath => Path.Combine(RootDirectory, "quickcut.db");
    public string ThumbnailDirectory => Path.Combine(RootDirectory, "thumbnails");
    public string LogDirectory => Path.Combine(RootDirectory, "logs");
    public string CacheDirectory => Path.Combine(RootDirectory, "cache");

    public AppPaths(string rootDirectory)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ThumbnailDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(CacheDirectory);
    }

    public static AppPaths CreateDefault()
    {
        var overridden = Environment.GetEnvironmentVariable("QUICKCUT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
            return new AppPaths(overridden);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(Path.Combine(local, "QuickCut"));
    }
}
