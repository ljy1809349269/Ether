using System.IO;

namespace Ether.Services;

public static class AppPaths
{
    private static readonly Lazy<string> LazyProjectOrAppDataRoot = new(ResolveDataDir);

    public static string DataDir => LazyProjectOrAppDataRoot.Value;
    public static string SqliteDictPath => Path.Combine(DataDir, "dict.sqlite");
    public static string UserDictsDir => Path.Combine(LocalAppDataDir, "user_dicts");
    public static string BundledDictsDir => Path.Combine(DataDir, "user_dicts");
    public static string OcrModelsDir => Path.Combine(DataDir, "ocr");
    public static string RawCacheDir => Path.Combine(DataDir, "raw_cache");

    public static string StandardRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KotoLens");
    public static string PortableRoot => Path.Combine(AppContext.BaseDirectory, "userdata");
    public static string LocationFile => Path.Combine(AppContext.BaseDirectory, "storage.location");
    public static string LocalAppDataDir { get; } = ResolveStorage(AppContext.BaseDirectory,StandardRoot);

    internal static string ResolveStorage(string app,string standard)
    {
        string file = Path.Combine(app,"storage.location");
        if (!File.Exists(file)) return standard;
        var value = File.ReadAllText(file).Trim();
        if (value == "portable") return Path.Combine(app,"userdata");
        if (value == "standard") return standard;
        if (Path.IsPathFullyQualified(value) && Directory.Exists(value)) return Path.GetFullPath(value);
        throw new IOException("找不到迁移后的数据目录。请连接对应磁盘或检查 storage.location。");
    }

    public static string SettingsPath => Path.Combine(LocalAppDataDir, "settings.json");

    public static void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(UserDictsDir);
        Directory.CreateDirectory(OcrModelsDir);
        Directory.CreateDirectory(LocalAppDataDir);
    }

    private static string ResolveDataDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var directData = Path.Combine(baseDir, "data");
        if (File.Exists(Path.Combine(directData, "dict.sqlite")) || Directory.Exists(Path.Combine(directData, "ocr")))
            return directData;

        var current = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && current is not null; i++)
        {
            var candidateData = Path.Combine(current.FullName, "data");
            if (File.Exists(Path.Combine(candidateData, "dict.sqlite")) ||
                Directory.Exists(Path.Combine(candidateData, "ocr")) ||
                File.Exists(Path.Combine(current.FullName, "Ether.csproj")))
            {
                return candidateData;
            }
            current = current.Parent;
        }

        return directData;
    }
}
