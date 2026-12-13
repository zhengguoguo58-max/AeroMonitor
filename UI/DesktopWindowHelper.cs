using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AeroMonitor.UI;

/// <summary>
/// Keeps AeroMonitor strictly on the desktop layer (HWND_BOTTOM, never above games or apps),
/// avoids Alt+Tab clutter, prevents focus stealing, and handles screen-capture affinity safely.
/// </summary>
public static class DesktopWindowHelper
{
    const int GWL_EXSTYLE = -20;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;

    const int WM_WINDOWPOSCHANGING = 0x0046;
    const int WM_MOUSEACTIVATE = 0x0021;
    const int MA_NOACTIVATE = 3;

    static readonly IntPtr HWND_BOTTOM = new(1);
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOZORDER = 0x0004;

    const uint WDA_NONE = 0x00000000;
    const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    public static void AttachDesktopLayer(Window window, bool noActivate)
    {
        window.Topmost = false;
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var helper = new WindowInteropHelper(window);
                IntPtr hwnd = helper.Handle;
                if (hwnd == IntPtr.Zero) return;

                long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
                exStyle |= WS_EX_TOOLWINDOW;
                if (noActivate) exStyle |= WS_EX_NOACTIVATE;
                SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

                var source = HwndSource.FromHwnd(hwnd);
                source?.AddHook((IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg == WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
                    {
                        try
                        {
                            var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                            if ((pos.flags & SWP_NOZORDER) == 0)
                            {
                                pos.hwndInsertAfter = HWND_BOTTOM;
                                Marshal.StructureToPtr(pos, lParam, false);
                            }
                        }
                        catch (Exception) { }
                    }
                    else if (noActivate && msg == WM_MOUSEACTIVATE)
                    {
                        handled = true;
                        return new IntPtr(MA_NOACTIVATE);
                    }
                    return IntPtr.Zero;
                });

                SendToDesktopBottom(window);
            }
            catch (Exception) { }
        };
    }

    public static void SendToDesktopBottom(Window window)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch (Exception) { }
    }

    /// <summary>
    /// Safely toggles capture exclusion (WDA_EXCLUDEFROMCAPTURE) without throwing on
    /// older Windows versions or elevated capture/recording software (UIPI-safe).
    /// </summary>
    public static void SetCaptureExcluded(Window window, bool exclude)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd != IntPtr.Zero)
                SetWindowDisplayAffinity(hwnd, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        }
        catch (Exception) { }
    }
}
