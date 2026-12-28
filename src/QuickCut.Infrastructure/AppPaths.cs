namespace QuickCut.Infrastructure;

public sealed class AppPaths
{
    public string RootDirectory { get; }
    public string DatabasePath => Path.Combine(RootDirectory, "quickcut.db");
    public string ThumbnailDirectory => Path.Combine(RootDirectory, "thumbnails");
    public string LogDirectory => Path.Combine(RootDirectory, "logs");

    /// <summary>独立缓存目录：Cache/Downloads、Cache/Thumbnails、Cache/Temp。</summary>
    public string CacheDirectory => Path.Combine(RootDirectory, "Cache");
    public string CacheDownloadsDirectory => Path.Combine(CacheDirectory, "Downloads");
    public string CacheThumbnailsDirectory => Path.Combine(CacheDirectory, "Thumbnails");
    public string CacheTempDirectory => Path.Combine(CacheDirectory, "Temp");

    public AppPaths(string rootDirectory)
    {
        RootDirectory = Path.GetFullPath(rootDirectory);
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(ThumbnailDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(CacheDownloadsDirectory);
        Directory.CreateDirectory(CacheThumbnailsDirectory);
        Directory.CreateDirectory(CacheTempDirectory);
    }

    public static AppPaths CreateDefault()
    {
        var overridden = Environment.GetEnvironmentVariable("QUICKCUT_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(overridden))
            return new AppPaths(overridden);

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new AppPaths(Path.Combine(local, "QuickCut"));
    }

    /// <summary>判断某个路径是否位于缓存目录内部（用于防止把导出目录设置到缓存里）。</summary>
    public bool IsInsideCache(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var cache = Path.GetFullPath(CacheDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(cache, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }
}
