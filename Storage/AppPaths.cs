using System.IO;

namespace AeroMonitor.Storage;

public static class AppPaths
{
    static string? cachedDataDir;

    /// <summary>
    /// Prefers portable <AppDir>/data when writable; falls back to %LocalAppData%/AeroMonitor/data
    /// so read-only installation directories (e.g. Program Files) work seamlessly.
    /// </summary>
    public static string DataDirectory
    {
        get
        {
            if (cachedDataDir != null) return cachedDataDir;
            string portable = Path.Combine(AppContext.BaseDirectory, "data");
            if (TryEnsureWritable(portable))
            {
                cachedDataDir = portable;
                return cachedDataDir;
            }
            string local = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AeroMonitor",
                "data");
            Directory.CreateDirectory(local);
            cachedDataDir = local;
            return cachedDataDir;
        }
    }

    public static string ModelsDirectory => EnsureSafeSubdir(Path.Combine(DataDirectory, "models"));
    public static string OllamaRootDirectory => EnsureSafeSubdir(Path.Combine(DataDirectory, "ollama"));
    public static string OllamaHomeDirectory => EnsureSafeSubdir(Path.Combine(OllamaRootDirectory, "home"));
    public static string OllamaModelsDirectory => EnsureSafeSubdir(Path.Combine(OllamaRootDirectory, "models"));
    public static string OllamaTempDirectory => EnsureSafeSubdir(Path.Combine(OllamaRootDirectory, "temp"));

    static bool TryEnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) return false;
            string probe = Path.Combine(dir, $".write-probe-{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string EnsureSafeSubdir(string path)
    {
        Directory.CreateDirectory(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"拒绝写入重解析点目录：{path}");
        return path;
    }
}
