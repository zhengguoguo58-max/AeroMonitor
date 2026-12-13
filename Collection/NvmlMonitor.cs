using System.Runtime.InteropServices;
using System.Text;

namespace AeroMonitor.Collection;

public record GpuSample(
    bool Available,
    string Name,
    double Utilization,
    ulong MemoryUsed,
    ulong MemoryTotal,
    double TemperatureC,
    double PowerWatts,
    uint GraphicsClockMhz)
{
    public static readonly GpuSample Unavailable = new(false, "未检测到 NVIDIA GPU", 0, 0, 0, 0, 0, 0);
    public double MemoryPercent => MemoryTotal > 0 ? Math.Clamp(100.0 * MemoryUsed / MemoryTotal, 0, 100) : 0;
}

/// <summary>
/// Read-only, zero-dependency NVIDIA GPU monitor via Windows system nvml.dll.
/// Gracefully degrades to GpuSample.Unavailable on non-NVIDIA machines.
/// </summary>
public sealed class NvmlMonitor : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct NvmlUtilization { public uint Gpu; public uint Memory; }

    [StructLayout(LayoutKind.Sequential)]
    struct NvmlMemory { public ulong Total; public ulong Free; public ulong Used; }

    const uint NvmlTemperatureGpu = 0;
    const uint NvmlClockGraphics = 0;

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlInit_v2();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlShutdown();
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetCount_v2(out uint count);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)] static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out NvmlUtilization utilization);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out NvmlMemory memory);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)] static extern int nvmlDeviceGetClockInfo(IntPtr device, uint clockType, out uint clockMhz);

    bool initialized;
    IntPtr device;
    string gpuName = "NVIDIA GPU";

    public NvmlMonitor()
    {
        TryInit();
    }

    void TryInit()
    {
        try
        {
            if (nvmlInit_v2() != 0) return;
            initialized = true;
            if (nvmlDeviceGetCount_v2(out uint count) != 0 || count == 0) return;
            if (nvmlDeviceGetHandleByIndex_v2(0, out device) != 0 || device == IntPtr.Zero) return;
            var sb = new StringBuilder(96);
            if (nvmlDeviceGetName(device, sb, (uint)sb.Capacity) == 0 && sb.Length > 0)
                gpuName = sb.ToString();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            initialized = false;
            device = IntPtr.Zero;
        }
        catch (Exception)
        {
            initialized = false;
            device = IntPtr.Zero;
        }
    }

    public GpuSample Capture()
    {
        if (!initialized || device == IntPtr.Zero) return GpuSample.Unavailable;
        try
        {
            double util = nvmlDeviceGetUtilizationRates(device, out var u) == 0 ? Math.Clamp(u.Gpu, 0, 100) : 0;
            ulong memUsed = 0, memTotal = 0;
            if (nvmlDeviceGetMemoryInfo(device, out var mem) == 0) { memUsed = mem.Used; memTotal = mem.Total; }
            double temp = nvmlDeviceGetTemperature(device, NvmlTemperatureGpu, out uint t) == 0 ? t : 0;
            double power = nvmlDeviceGetPowerUsage(device, out uint mw) == 0 ? mw / 1000.0 : 0;
            uint clock = nvmlDeviceGetClockInfo(device, NvmlClockGraphics, out uint mhz) == 0 ? mhz : 0;
            return new GpuSample(true, gpuName, util, memUsed, memTotal, temp, power, clock);
        }
        catch (Exception)
        {
            return GpuSample.Unavailable;
        }
    }

    public void Dispose()
    {
        if (!initialized) return;
        initialized = false;
        device = IntPtr.Zero;
        try { nvmlShutdown(); } catch { }
    }
}
