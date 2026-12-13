using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AeroMonitor.Collection;

public enum GameModeState
{
    /// <summary>Normal desktop usage.</summary>
    Normal = 0,
    /// <summary>Fullscreen/borderless game is active on another monitor (AeroMonitor is still visible).</summary>
    GameVisible = 1,
    /// <summary>Fullscreen/borderless game covers AeroMonitor's monitor (or exclusive D3D fullscreen).</summary>
    GameOccluded = 2
}

/// <summary>
/// Zero-intrusion fullscreen / borderless-fullscreen game detector.
/// Uses ONLY read-only shell and window-geometry Win32 APIs — NEVER calls OpenProcess,
/// so it is 100% safe with kernel anti-cheat drivers (Vanguard, ACE, EAC, BattlEye, etc.).
/// </summary>
public static class GameModeDetector
{
    const uint MONITOR_DEFAULTTONEAREST = 2;
    const int QUNS_BUSY = 2;
    const int QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    const int QUNS_PRESENTATION_MODE = 4;

    static readonly int CurrentPid = Environment.ProcessId;

    static readonly HashSet<string> DesktopShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd",
        "MultitaskingViewFrame",
        "ForegroundStaging"
    };

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int pquns);

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    public static GameModeState Detect(IntPtr ownMonitorHwnd)
    {
        try
        {
            IntPtr ownMonitor = ownMonitorHwnd != IntPtr.Zero
                ? MonitorFromWindow(ownMonitorHwnd, MONITOR_DEFAULTTONEAREST)
                : IntPtr.Zero;

            // 1. Check official Windows D3D exclusive fullscreen / busy notification state
            if (SHQueryUserNotificationState(out int state) == 0)
            {
                if (state == QUNS_RUNNING_D3D_FULL_SCREEN)
                    return GameModeState.GameOccluded;
                if (state is QUNS_BUSY or QUNS_PRESENTATION_MODE)
                {
                    IntPtr fgBusy = GetForegroundWindow();
                    if (fgBusy != IntPtr.Zero && IsSameMonitor(fgBusy, ownMonitor))
                        return GameModeState.GameOccluded;
                    return GameModeState.GameVisible;
                }
            }

            // 2. Check foreground window bounds against its monitor (catches borderless-fullscreen games)
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || !IsWindowVisible(fg) || IsIconic(fg))
                return GameModeState.Normal;

            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0 || pid == (uint)CurrentPid)
                return GameModeState.Normal;

            var cls = new StringBuilder(64);
            if (GetClassName(fg, cls, cls.Capacity) > 0 && DesktopShellClasses.Contains(cls.ToString()))
                return GameModeState.Normal;

            if (!GetWindowRect(fg, out RECT winRect))
                return GameModeState.Normal;

            IntPtr fgMonitor = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            if (fgMonitor == IntPtr.Zero)
                return GameModeState.Normal;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(fgMonitor, ref mi))
                return GameModeState.Normal;

            // Fullscreen or borderless-fullscreen covers the entire monitor rect (including taskbar area)
            const int tolerance = 2;
            bool coversMonitor =
                winRect.Left <= mi.rcMonitor.Left + tolerance &&
                winRect.Top <= mi.rcMonitor.Top + tolerance &&
                winRect.Right >= mi.rcMonitor.Right - tolerance &&
                winRect.Bottom >= mi.rcMonitor.Bottom - tolerance;

            if (!coversMonitor)
                return GameModeState.Normal;

            if (ownMonitor == IntPtr.Zero || fgMonitor == ownMonitor)
                return GameModeState.GameOccluded;

            return GameModeState.GameVisible;
        }
        catch (Exception)
        {
            return GameModeState.Normal;
        }
    }

    static bool IsSameMonitor(IntPtr fgHwnd, IntPtr ownMonitor)
    {
        if (ownMonitor == IntPtr.Zero) return true;
        IntPtr fgMonitor = MonitorFromWindow(fgHwnd, MONITOR_DEFAULTTONEAREST);
        return fgMonitor == IntPtr.Zero || fgMonitor == ownMonitor;
    }
}

/// <summary>
/// Manages process CPU priority and Windows 11 Efficiency Mode (EcoQoS) so AeroMonitor
/// never competes with foreground games for CPU time or scheduler quanta.
/// </summary>
public static class ProcessPerformanceHelper
{
    const int ProcessPowerThrottling = 4;
    const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        uint processInformationSize);

    static bool? lastEcoState;

    public static void ApplyBackgroundEfficiency(bool gameMode)
    {
        if (lastEcoState == gameMode) return;
        lastEcoState = gameMode;

        try
        {
            using var proc = Process.GetCurrentProcess();
            proc.PriorityClass = gameMode ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;

            var throttling = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                StateMask = gameMode ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0
            };
            SetProcessInformation(
                proc.Handle,
                ProcessPowerThrottling,
                ref throttling,
                (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch (Exception) { }
    }
}
