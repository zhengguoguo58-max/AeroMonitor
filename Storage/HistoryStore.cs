using System.IO;
using System.Text.Json;
using AeroMonitor.Collection;

namespace AeroMonitor.Storage;

public record MetricPoint(DateTime Time, double Cpu, double Memory, double DiskRead, double DiskWrite, double Download, double Upload, double? Gpu = null, double? GpuTemp = null);
public record HealthEvent(DateTime Time, string Message);

public sealed class HistoryStore
{
    const int MaxMetricLinesBeforeCompact = 2000;
    const int MaxEventRetainCount = 200;
    const int MaxEventLinesBeforeCompact = 400;

    readonly object sync = new();
    readonly string directory = AppPaths.DataDirectory;
    readonly HashSet<string> active = new();
    public List<MetricPoint> Points { get; } = new();
    public List<HealthEvent> Events { get; } = new();
    DateTime lastSave;
    int metricFileLines;
    int eventFileLines;

    public Thresholds Thresholds { get; set; } = new();

    public List<MetricPoint> GetPointsSnapshot()
    {
        lock (sync) return new List<MetricPoint>(Points);
    }

    public List<HealthEvent> GetEventsSnapshot()
    {
        lock (sync) return new List<HealthEvent>(Events);
    }

    public HistoryStore()
    {
        Directory.CreateDirectory(directory);
        metricFileLines = Load("metrics.jsonl", Points);
        eventFileLines = Load("events.jsonl", Events);

        DateTime cutoff = DateTime.Now.AddHours(-24);
        int removedMetrics = Points.RemoveAll(x => x.Time < cutoff);
        if (removedMetrics > 0 || metricFileLines > MaxMetricLinesBeforeCompact)
            Compact("metrics.jsonl", Points, ref metricFileLines);

        if (Events.Count > MaxEventRetainCount)
        {
            Events.RemoveRange(0, Events.Count - MaxEventRetainCount);
            Compact("events.jsonl", Events, ref eventFileLines);
        }
        else if (eventFileLines > MaxEventLinesBeforeCompact)
        {
            Compact("events.jsonl", Events, ref eventFileLines);
        }
    }

    int Load<T>(string name, List<T> target)
    {
        string path = Path.Combine(directory, name);
        if (!File.Exists(path)) return 0;
        int lines = 0;
        foreach (string line in File.ReadLines(path))
        {
            lines++;
            try
            {
                var item = JsonSerializer.Deserialize<T>(line);
                if (item != null) target.Add(item);
            }
            catch (JsonException) { }
        }
        return lines;
    }

    void Append<T>(string name, T item) =>
        File.AppendAllText(Path.Combine(directory, name), JsonSerializer.Serialize(item) + Environment.NewLine);

    void Compact<T>(string name, List<T> items, ref int lineCounter)
    {
        string target = Path.Combine(directory, name);
        string temp = target + ".tmp";
        File.WriteAllLines(temp, items.Select(x => JsonSerializer.Serialize(x)));
        File.Move(temp, target, overwrite: true);
        lineCounter = items.Count;
    }

    public string Record(Snapshot s)
    {
        lock (sync)
        {
            if ((s.Time - lastSave).TotalSeconds >= 60)
            {
                var p = new MetricPoint(
                    s.Time, s.Cpu, s.MemoryPercent, s.DiskRead, s.DiskWrite, s.Download, s.Upload,
                    s.Gpu is { Available: true } ? s.Gpu.Utilization : null,
                    s.Gpu is { Available: true } ? s.Gpu.TemperatureC : null);
                Append("metrics.jsonl", p);
                metricFileLines++;
                Points.Add(p);
                Points.RemoveAll(x => x.Time < s.Time.AddHours(-24));
                if (metricFileLines > MaxMetricLinesBeforeCompact)
                    Compact("metrics.jsonl", Points, ref metricFileLines);
                lastSave = s.Time;
            }

            var warnings = new List<string>();
            if (s.Cpu >= Thresholds.Cpu) warnings.Add($"CPU ≥ {Thresholds.Cpu}%");
            if (s.MemoryPercent >= Thresholds.Memory) warnings.Add($"内存 ≥ {Thresholds.Memory}%");
            if (s.DiskTotal > 0 && s.DiskFree / (double)s.DiskTotal * 100 < Thresholds.DiskFree)
                warnings.Add($"系统盘可用空间 < {Thresholds.DiskFree}%");

            foreach (string warning in warnings)
            {
                if (active.Add(warning))
                {
                    var ev = new HealthEvent(s.Time, warning);
                    Append("events.jsonl", ev);
                    eventFileLines++;
                    Events.Add(ev);
                    if (Events.Count > MaxEventRetainCount)
                        Events.RemoveRange(0, Events.Count - MaxEventRetainCount);
                    if (eventFileLines > MaxEventLinesBeforeCompact)
                        Compact("events.jsonl", Events, ref eventFileLines);
                }
            }

            active.IntersectWith(warnings);
            return string.Join("；", warnings);
        }
    }
}
