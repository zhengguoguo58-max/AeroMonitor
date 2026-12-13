using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace AeroMonitor.Collection;

public record ProcessSample(string Name, int Pid, double Cpu, long Memory);

public record Snapshot(
    DateTime Time,
    double Cpu,
    double MemoryPercent,
    ulong MemoryUsed,
    ulong MemoryTotal,
    long DiskFree,
    long DiskTotal,
    double DiskRead,
    double DiskWrite,
    double Download,
    double Upload,
    List<ProcessSample> Processes,
    bool IsPhysicalDiskIo = false,
    GpuSample? Gpu = null,
    int OllamaProcessCount = 0,
    double OllamaCpu = 0,
    long OllamaMemory = 0);

public sealed class MonitorCollector : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct MemoryStatus { public uint Length, Load; public ulong TotalPhysical, AvailablePhysical, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended; }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] struct PdhFmtCounterValue { public uint CStatus; public double DoubleValue; }

    const uint PdhFmtDouble = 0x00000200;

    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetProcessIoCounters(IntPtr process, out IoCounters counters);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQuery(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounter(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PdhFmtCounterValue value);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);

    readonly object sync = new();
    readonly Dictionary<int, (long ticks, DateTime started, ulong read, ulong write)> previous = new();
    readonly NvmlMonitor nvml = new();
    long oldIdle, oldKernel, oldUser, oldDown, oldUp;
    DateTime last, lastProcesses, lastNicRefresh, lastDiskSpaceRefresh;
    List<ProcessSample> cachedProcesses = new();
    NetworkInterface[] cachedNics = Array.Empty<NetworkInterface>();
    string cachedNicSignature = string.Empty;
    volatile bool nicCacheDirty = true;
    double cachedRead, cachedWrite, cachedPhysRead, cachedPhysWrite;
    long cachedDiskFree, cachedDiskTotal;
    GpuSample cachedGpu = GpuSample.Unavailable;
    int cachedOllamaCount;
    double cachedOllamaCpu;
    long cachedOllamaMem;

    IntPtr pdhQuery;
    IntPtr pdhReadCounter;
    IntPtr pdhWriteCounter;
    bool pdhReady;
    bool pdhPrimed;

    public MonitorCollector()
    {
        TryInitPdh();
        try { NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged; } catch { }
    }

    void OnNetworkAddressChanged(object? sender, EventArgs e) => nicCacheDirty = true;

    public void ResetDeltas()
    {
        lock (sync)
        {
            last = default;
            oldDown = 0;
            oldUp = 0;
            pdhPrimed = false;
        }
    }

    void TryInitPdh()
    {
        try
        {
            if (PdhOpenQuery(null, IntPtr.Zero, out pdhQuery) != 0) return;
            if (PdhAddEnglishCounter(pdhQuery, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec", IntPtr.Zero, out pdhReadCounter) != 0 ||
                PdhAddEnglishCounter(pdhQuery, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec", IntPtr.Zero, out pdhWriteCounter) != 0)
            {
                PdhCloseQuery(pdhQuery);
                pdhQuery = IntPtr.Zero;
                return;
            }
            PdhCollectQueryData(pdhQuery);
            pdhReady = true;
        }
        catch (Exception)
        {
            if (pdhQuery != IntPtr.Zero) { try { PdhCloseQuery(pdhQuery); } catch { } pdhQuery = IntPtr.Zero; }
            pdhReady = false;
        }
    }

    bool TrySamplePhysicalDisk(out double readBytesPerSec, out double writeBytesPerSec)
    {
        readBytesPerSec = 0;
        writeBytesPerSec = 0;
        if (!pdhReady || pdhQuery == IntPtr.Zero) return false;
        if (PdhCollectQueryData(pdhQuery) != 0) return false;
        if (!pdhPrimed) { pdhPrimed = true; return true; }
        if (PdhGetFormattedCounterValue(pdhReadCounter, PdhFmtDouble, out _, out var r) != 0 ||
            PdhGetFormattedCounterValue(pdhWriteCounter, PdhFmtDouble, out _, out var w) != 0)
            return false;
        readBytesPerSec = double.IsFinite(r.DoubleValue) && r.DoubleValue >= 0 ? r.DoubleValue : 0;
        writeBytesPerSec = double.IsFinite(w.DoubleValue) && w.DoubleValue >= 0 ? w.DoubleValue : 0;
        return true;
    }

    public Snapshot Capture(bool includeProcesses = true, bool includeDetailed = true, bool includeGpu = true, bool gameSafe = false)
    {
        lock (sync)
        {
            var now = DateTime.UtcNow;
            double seconds = last == default ? 0 : (now - last).TotalSeconds;
            if (!GetSystemTimes(out long idle, out long kernel, out long user))
                throw new InvalidOperationException("无法读取系统 CPU 时间");
            long total = kernel - oldKernel + user - oldUser;
            double cpu = seconds > 0 && total > 0 ? Math.Clamp(100.0 * (total - (idle - oldIdle)) / total, 0, 100) : 0;
            oldIdle = idle; oldKernel = kernel; oldUser = user;

            var memory = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (!GlobalMemoryStatusEx(ref memory))
                throw new InvalidOperationException("无法读取内存状态");

            // Cache active NIC list (refresh every 30s or on NetworkAddressChanged) to avoid
            // 1Hz full adapter enumeration & kernel network stack contention during online games.
            bool nicSetChanged = false;
            if (nicCacheDirty || lastNicRefresh == default || (now - lastNicRefresh).TotalSeconds >= 30.0)
            {
                try
                {
                    var activeNics = NetworkInterface.GetAllNetworkInterfaces()
                        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                        .ToArray();
                    string sig = string.Join("|", activeNics.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal));
                    if (sig != cachedNicSignature)
                    {
                        cachedNicSignature = sig;
                        nicSetChanged = true;
                    }
                    cachedNics = activeNics;
                    lastNicRefresh = now;
                    nicCacheDirty = false;
                }
                catch (NetworkInformationException) { }
            }

            long down = 0, up = 0;
            foreach (var nic in cachedNics)
                try { var s = nic.GetIPStatistics(); down += s.BytesReceived; up += s.BytesSent; } catch (NetworkInformationException) { nicCacheDirty = true; }
            // Re-baseline cleanly if NIC set changed (e.g. VPN / game booster connect or disconnect)
            // to prevent bogus multi-GB/s spikes.
            double download = (seconds > 0 && !nicSetChanged && down >= oldDown) ? (down - oldDown) / seconds : 0;
            double upload = (seconds > 0 && !nicSetChanged && up >= oldUp) ? (up - oldUp) / seconds : 0;
            oldDown = down; oldUp = up;

            // Never enumerate processes / open handles in game-safe mode (avoids anti-cheat OpenProcess stutters).
            if (includeProcesses && !gameSafe && (lastProcesses == default || (now - lastProcesses).TotalSeconds >= 2.5))
            {
                double processSeconds = lastProcesses == default ? 0 : (now - lastProcesses).TotalSeconds;
                // If process baseline is stale (>15s, e.g. user was collapsed/on another tab),
                // take a fresh baseline now and allow a quick 1s follow-up sample.
                bool staleBaseline = processSeconds > 15.0;
                if (staleBaseline) processSeconds = 0;
                var samples = new List<ProcessSample>();
                var current = new Dictionary<int, (long, DateTime, ulong, ulong)>();
                double read = 0, write = 0;
                bool needProcessIo = !pdhReady;
                foreach (var p in Process.GetProcesses())
                {
                    using (p) try
                    {
                        int id = p.Id;
                        if (id <= 4) continue;
                        string name = p.ProcessName;
                        long ticks = p.TotalProcessorTime.Ticks;
                        DateTime started = p.StartTime.ToUniversalTime();
                        long working = p.WorkingSet64;
                        ulong r = 0, w = 0;
                        if (needProcessIo && GetProcessIoCounters(p.Handle, out var io)) { r = io.ReadBytes; w = io.WriteBytes; }
                        double pc = 0;
                        if (processSeconds > 0 && previous.TryGetValue(id, out var old) && old.started == started)
                        {
                            pc = Math.Clamp((ticks - old.ticks) / (processSeconds * TimeSpan.TicksPerSecond * Environment.ProcessorCount) * 100, 0, 100);
                            if (needProcessIo)
                            {
                                if (r >= old.read) read += (r - old.read) / processSeconds;
                                if (w >= old.write) write += (w - old.write) / processSeconds;
                            }
                        }
                        current[id] = (ticks, started, r, w);
                        samples.Add(new(name, id, pc, working));
                    }
                    catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                }
                previous.Clear();
                foreach (var item in current) previous[item.Key] = item.Value;
                cachedProcesses = samples;
                cachedRead = read;
                cachedWrite = write;
                cachedOllamaCount = 0;
                cachedOllamaCpu = 0;
                cachedOllamaMem = 0;
                foreach (var item in samples)
                {
                    if (item.Name.Contains("ollama", StringComparison.OrdinalIgnoreCase))
                    {
                        cachedOllamaCount++;
                        cachedOllamaCpu += item.Cpu;
                        cachedOllamaMem += item.Memory;
                    }
                }
                // If we just reset a stale baseline, backdate lastProcesses by 1.5s so the very next 1s tick gives live CPU%
                lastProcesses = staleBaseline ? now.AddSeconds(-1.5) : now;
            }

            bool physicalDisk = false;
            if (includeDetailed && !gameSafe)
            {
                physicalDisk = TrySamplePhysicalDisk(out double physRead, out double physWrite);
                if (physicalDisk) { cachedPhysRead = physRead; cachedPhysWrite = physWrite; }
            }
            double diskRead = physicalDisk ? cachedPhysRead : (pdhReady ? cachedPhysRead : cachedRead);
            double diskWrite = physicalDisk ? cachedPhysWrite : (pdhReady ? cachedPhysWrite : cachedWrite);

            // Cache disk free space (refresh every 15s instead of 1Hz)
            if (!gameSafe && (lastDiskSpaceRefresh == default || (now - lastDiskSpaceRefresh).TotalSeconds >= 15.0))
            {
                try
                {
                    var disk = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
                    cachedDiskFree = disk.AvailableFreeSpace;
                    cachedDiskTotal = disk.TotalSize;
                    lastDiskSpaceRefresh = now;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            long free = cachedDiskFree, capacity = cachedDiskTotal;

            if (includeGpu)
                cachedGpu = nvml.Capture(detailed: includeDetailed, gameSafe: gameSafe);
            GpuSample gpu = cachedGpu;

            last = now;
            return new(
                now.ToLocalTime(),
                cpu,
                memory.Load,
                memory.TotalPhysical - memory.AvailablePhysical,
                memory.TotalPhysical,
                free,
                capacity,
                diskRead,
                diskWrite,
                download,
                upload,
                cachedProcesses,
                physicalDisk,
                gpu,
                cachedOllamaCount,
                cachedOllamaCpu,
                cachedOllamaMem);
        }
    }

    public void Dispose()
    {
        try { NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged; } catch { }
        lock (sync)
        {
            if (pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(pdhQuery); } catch { }
                pdhQuery = IntPtr.Zero;
            }
            pdhReady = false;
            nvml.Dispose();
        }
    }
}
