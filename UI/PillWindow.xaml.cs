using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace AeroMonitor.UI;

/// <summary>
/// Independent layered window for the always-on edge glass pill.
/// Because its HWND never resizes when the dashboard panel opens or closes,
/// the pill is physically 100% flicker-free and jump-free.
/// </summary>
public partial class PillWindow : Window
{
    public const double HorizontalWidth = 420;
    public const double HorizontalHeight = 44;
    public const double VerticalWidth = 58;
    public const double VerticalHeight = 276;

    [StructLayout(LayoutKind.Sequential)] struct WinPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out WinPoint pt);

    bool mouseDown;
    Point dragStartScreen;
    double dragStartLeft;
    double dragStartTop;
    string? lastCpuText, lastMemText, lastGpuText, lastNetText;
    bool? lastHasGpu, lastHasWarning;
    (double cpu, double mem, bool hasGpu, double gpuUtil, double downMb, bool hasWarning)? lastTelemetry;

    public IntPtr NativeHandle => new WindowInteropHelper(this).Handle;

    public MainWindow.DockEdge DockEdge { get; private set; } = MainWindow.DockEdge.Top;
    public double AnchorRatio { get; private set; } = 0.5;
    public bool IsPositionLocked { get; private set; }
    public bool IsDragging { get; private set; }
    public bool IsVertical => DockEdge is MainWindow.DockEdge.Left or MainWindow.DockEdge.Right;

    public event Action? PillClicked;
    public event Action? PillDragStarted;
    public event Action<MainWindow.DockEdge, double>? PillDockChanged;

    public PillWindow()
    {
        InitializeComponent();
        DesktopWindowHelper.AttachDesktopLayer(this, noActivate: true);
        SourceInitialized += (_, _) =>
        {
            // Render the tiny always-on pill in software so it never creates D3D9 GPU contention
            // or context-switch stutters against fullscreen/borderless DirectX/Vulkan games.
            if (PresentationSource.FromVisual(this) is HwndSource hs && hs.CompositionTarget != null)
                hs.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
        };
        TopPill.LostMouseCapture += TopPill_LostMouseCapture;
        Loaded += (_, _) => ApplyOrientationAndSnap();
    }

    void TopPill_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (!mouseDown && !IsDragging) return;
        bool wasDragging = IsDragging;
        mouseDown = false;
        IsDragging = false;
        if (wasDragging) ApplyOrientationAndSnap();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (!IsDragging) ApplyOrientationAndSnap();
    }

    Point GetCursorDip()
    {
        if (!GetCursorPos(out var pt)) return new Point(0, 0);
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        return new Point(pt.X * dpiX, pt.Y * dpiY);
    }

    public void Configure(MainWindow.DockEdge edge, double ratio, bool locked)
    {
        DockEdge = edge;
        AnchorRatio = Math.Clamp(ratio, 0.0, 1.0);
        SetPositionLocked(locked);
        ApplyOrientationAndSnap();
    }

    public void SetPositionLocked(bool locked)
    {
        IsPositionLocked = locked;
        TopPill.Cursor = locked ? Cursors.Hand : Cursors.SizeAll;
        PillLockIcon.Visibility = VPillLockIcon.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;
    }

    public void UpdateChevron(bool expanded)
    {
        PillChevron.Text = DockEdge switch
        {
            MainWindow.DockEdge.Top => expanded ? "\uE70E" : "\uE70D",
            MainWindow.DockEdge.Bottom => expanded ? "\uE70D" : "\uE70E",
            _ => "\uE70D"
        };
        VPillChevron.Text = DockEdge switch
        {
            MainWindow.DockEdge.Left => expanded ? "\uE76B" : "\uE76C",
            MainWindow.DockEdge.Right => expanded ? "\uE76C" : "\uE76B",
            _ => "\uE76C"
        };
    }

    public void UpdateTelemetry(double cpu, double mem, bool hasGpu, double gpuUtil, double downMb, bool hasWarning)
    {
        lastTelemetry = (cpu, mem, hasGpu, gpuUtil, downMb, hasWarning);
        bool v = IsVertical;
        string cpuText = $"{cpu:F0}%";
        string memText = $"{mem:F0}%";
        string gpuText = hasGpu ? $"{gpuUtil:F0}%" : string.Empty;
        string netText = v ? $"{downMb:F1}M" : $"↓ {downMb:F1} MB/s";

        if (cpuText != lastCpuText)
        {
            lastCpuText = cpuText;
            if (v) VPillCpuText.Text = cpuText;
            else PillCpuText.Text = cpuText;
        }
        if (memText != lastMemText)
        {
            lastMemText = memText;
            if (v) VPillMemText.Text = memText;
            else PillMemText.Text = memText;
        }
        if (hasGpu != lastHasGpu)
        {
            lastHasGpu = hasGpu;
            var vis = hasGpu ? Visibility.Visible : Visibility.Collapsed;
            PillGpuGroup.Visibility = VPillGpuGroup.Visibility = vis;
        }
        if (hasGpu && gpuText != lastGpuText)
        {
            lastGpuText = gpuText;
            if (v) VPillGpuText.Text = gpuText;
            else PillGpuText.Text = gpuText;
        }
        if (netText != lastNetText)
        {
            lastNetText = netText;
            if (v) VPillNetText.Text = netText;
            else PillNetText.Text = netText;
        }
        if (hasWarning != lastHasWarning)
        {
            lastHasWarning = hasWarning;
            var brush = (Brush)FindResource(hasWarning ? "SignalRedBrush" : "SignalGreenBrush");
            PillHealthDot.Fill = VPillHealthDot.Fill = brush;
        }
    }

    public bool IsCursorInside(double margin = 10)
    {
        Point pt = GetCursorDip();
        return pt.X >= Left - margin && pt.X <= Left + Width + margin &&
               pt.Y >= Top - margin && pt.Y <= Top + Height + margin;
    }

    void ApplyOrientationVisuals()
    {
        bool v = IsVertical;
        PillHorizontal.Visibility = v ? Visibility.Collapsed : Visibility.Visible;
        PillVertical.Visibility = v ? Visibility.Visible : Visibility.Collapsed;
        TopPill.CornerRadius = new CornerRadius(v ? 20 : 16);
        PillSheen.CornerRadius = new CornerRadius(v ? 19 : 15);
        lastCpuText = lastMemText = lastGpuText = lastNetText = null;
        lastHasGpu = lastHasWarning = null;
        if (lastTelemetry is { } t)
            UpdateTelemetry(t.cpu, t.mem, t.hasGpu, t.gpuUtil, t.downMb, t.hasWarning);
    }

    public void ApplyOrientationAndSnap()
    {
        ApplyOrientationVisuals();
        var area = SystemParameters.WorkArea;
        if (IsVertical)
        {
            Width = VerticalWidth;
            Height = VerticalHeight;
            Left = DockEdge == MainWindow.DockEdge.Left ? area.Left : area.Right - Width;
            Top = area.Top + Math.Max(0, area.Height - Height) * AnchorRatio;
        }
        else
        {
            Width = HorizontalWidth;
            Height = HorizontalHeight;
            Left = area.Left + Math.Max(0, area.Width - Width) * AnchorRatio;
            Top = DockEdge == MainWindow.DockEdge.Top ? area.Top : area.Bottom - Height;
        }
        UpdateChevron(false);
    }

    static MainWindow.DockEdge DetectNearestEdge(Point center)
    {
        var area = SystemParameters.WorkArea;
        double dTop = Math.Max(0, center.Y - area.Top) / Math.Max(1, area.Height);
        double dBottom = Math.Max(0, area.Bottom - center.Y) / Math.Max(1, area.Height);
        double dLeft = Math.Max(0, center.X - area.Left) / Math.Max(1, area.Width);
        double dRight = Math.Max(0, area.Right - center.X) / Math.Max(1, area.Width);

        if (dLeft < 0.16 && dLeft <= dRight && dLeft <= dTop && dLeft <= dBottom) return MainWindow.DockEdge.Left;
        if (dRight < 0.16 && dRight <= dLeft && dRight <= dTop && dRight <= dBottom) return MainWindow.DockEdge.Right;

        double min = Math.Min(Math.Min(dTop, dBottom), Math.Min(dLeft, dRight));
        if (min == dLeft) return MainWindow.DockEdge.Left;
        if (min == dRight) return MainWindow.DockEdge.Right;
        if (min == dBottom) return MainWindow.DockEdge.Bottom;
        return MainWindow.DockEdge.Top;
    }

    void TopPill_MouseDown(object sender, MouseButtonEventArgs e)
    {
        mouseDown = true;
        IsDragging = false;
        dragStartScreen = GetCursorDip();
        dragStartLeft = Left;
        dragStartTop = Top;
        if (!IsPositionLocked) TopPill.CaptureMouse();
    }

    void TopPill_MouseMove(object sender, MouseEventArgs e)
    {
        if (!mouseDown || IsPositionLocked || e.LeftButton != MouseButtonState.Pressed) return;
        Point cur = GetCursorDip();
        double dx = cur.X - dragStartScreen.X;
        double dy = cur.Y - dragStartScreen.Y;

        if (!IsDragging && (Math.Abs(dx) > 6 || Math.Abs(dy) > 6))
        {
            IsDragging = true;
            PillDragStarted?.Invoke();
        }
        if (!IsDragging) return;

        Left = dragStartLeft + dx;
        Top = dragStartTop + dy;

        var center = new Point(Left + Width / 2.0, Top + Height / 2.0);
        var preview = DetectNearestEdge(center);
        if (preview != DockEdge)
        {
            bool wasVertical = IsVertical;
            DockEdge = preview;
            ApplyOrientationVisuals();
            if (wasVertical != IsVertical)
            {
                Width = IsVertical ? VerticalWidth : HorizontalWidth;
                Height = IsVertical ? VerticalHeight : HorizontalHeight;
                Left = cur.X - Width / 2.0;
                Top = cur.Y - Height / 2.0;
                dragStartLeft = Left;
                dragStartTop = Top;
                dragStartScreen = cur;
            }
        }
    }

    void TopPill_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!mouseDown) return;
        bool wasDragging = IsDragging;
        mouseDown = false;
        IsDragging = false;
        if (TopPill.IsMouseCaptured) TopPill.ReleaseMouseCapture();

        if (wasDragging)
        {
            var area = SystemParameters.WorkArea;
            var center = new Point(Left + Width / 2.0, Top + Height / 2.0);
            DockEdge = DetectNearestEdge(center);
            AnchorRatio = IsVertical
                ? Math.Clamp((Top - area.Top) / Math.Max(1, area.Height - VerticalHeight), 0.0, 1.0)
                : Math.Clamp((Left - area.Left) / Math.Max(1, area.Width - HorizontalWidth), 0.0, 1.0);
            ApplyOrientationAndSnap();
            PillDockChanged?.Invoke(DockEdge, AnchorRatio);
            return;
        }

        PillClicked?.Invoke();
    }
}
