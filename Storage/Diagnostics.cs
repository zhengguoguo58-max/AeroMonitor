using System.IO;
using System.Text.Json;

namespace AeroMonitor.Storage;

public sealed class Thresholds
{
    public double Cpu { get; set; } = 90;
    public double Memory { get; set; } = 90;
    public double DiskFree { get; set; } = 10;
    static string PathName => Path.Combine(AppPaths.DataDirectory, "thresholds.json");
    public static Thresholds Load() { if (!File.Exists(PathName)) return new(); var result = JsonSerializer.Deserialize<Thresholds>(File.ReadAllText(PathName)) ?? new(); result.Validate(); return result; }
    public void Validate() { if (!double.IsFinite(Cpu) || !double.IsFinite(Memory) || !double.IsFinite(DiskFree) || Cpu <= 0 || Cpu > 100 || Memory <= 0 || Memory > 100 || DiskFree <= 0 || DiskFree > 100) throw new ArgumentOutOfRangeException(nameof(Cpu), "阈值须大于 0 且不超过 100。"); }
    public void Save() { Validate(); Directory.CreateDirectory(Path.GetDirectoryName(PathName)!); File.WriteAllText(PathName, JsonSerializer.Serialize(this)); }
}

public static class Diagnostics
{
    public static void Log(string category, Exception ex)
    {
        try
        {
            string dir = AppPaths.DataDirectory;
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "errors.log"), $"{DateTime.Now:O} {category}: {ex.GetType().Name}{Environment.NewLine}");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
