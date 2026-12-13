using System.IO;
using System.Text.Json;

namespace AeroMonitor.Storage;

public sealed class SettingsStore
{
    readonly string path = Path.Combine(AppPaths.DataDirectory, "settings.json");
    public bool? Load() { if (!File.Exists(path)) return null; return JsonSerializer.Deserialize<bool>(File.ReadAllText(path)); }
    public void Save(bool enabled) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, JsonSerializer.Serialize(enabled)); }
}
