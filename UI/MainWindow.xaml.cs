using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using AeroMonitor.AI;
using AeroMonitor.Collection;
using AeroMonitor.Storage;
using Microsoft.Win32;
using Path = System.IO.Path;
using WinForms = System.Windows.Forms;
using GdiIcon = System.Drawing.Icon;

namespace AeroMonitor.UI;

public partial class MainWindow : Window
{
    public enum DockEdge { Top, Bottom, Left, Right }
    sealed record ProcessRow(string Name, int Pid, double Cpu, long Memory, string MemoryDisplay, double CpuBarWidth);
    sealed record LayoutPrefs(double Width, double Height, bool Pinned, DockEdge Edge = DockEdge.Top, double AnchorRatio = 0.5, bool PositionLocked = false, bool HideFromCapture = false, bool GameAutoPause = true);

    [StructLayout(LayoutKind.Sequential)] struct WinPoint { public int X, Y; }
    [DllImport("user32.dll")] static extern bool GetCursorPos(out WinPoint pt);
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(IntPtr proc, IntPtr min, IntPtr max);

    const double MinExpandedWidth = 720;
    const double MinExpandedHeight = 440;

    readonly MonitorCollector collector = new();
    readonly List<Snapshot> history = new();
    readonly SettingsStore settings = new();
    readonly OllamaClient ai = new();
    readonly IsolatedOllamaManager isolatedOllama = new();
    readonly DispatcherTimer sampleTimer;
    readonly PillWindow pillWindow = new();

    WinForms.NotifyIcon? trayIcon;
    WinForms.ToolStripMenuItem? trayAutoStartItem;
    WinForms.ToolStripMenuItem? trayHideCaptureItem;
    WinForms.ToolStripMenuItem? trayGamePauseItem;
    Stream? trayIconStream;

    Snapshot? latest;
    HistoryStore? store;
    bool ready;
    bool busy;
    bool aiInitialized;
    bool prefsUiReady;
    bool isCapturing;
    bool isExpanded;
    bool isPinned;
    bool isPositionLocked;
    bool hideFromCapture;
    bool gameAutoPause = true;
    bool isSessionLocked;
    GameModeState currentGameMode = GameModeState.Normal;
    bool isModalOpen;
    bool isResizing;
    bool collectorHasCapturedOnce;
    DockEdge dockEdge = DockEdge.Top;
    double anchorRatio = 0.5;
    int tickCounter;
    bool warmedUp;
    bool chartPaused;
    int? chartHoverIndex;
    double expandedWidth = 880;
    double expandedHeight = 540;
    int sizePresetIndex = 1;

    List<RunningModelInfo> runningModels = new();
    CancellationTokenSource? downloadCancellation;
    CancellationTokenSource? askCancellation;

    static readonly Brush CpuStroke = new SolidColorBrush(Color.FromRgb(79, 156, 249));
    static readonly Brush MemStroke = new SolidColorBrush(Color.FromRgb(52, 199, 137));
    static readonly Brush GpuStroke = new SolidColorBrush(Color.FromRgb(245, 166, 35));
    static readonly Brush GridStroke = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255));
    static readonly Brush ThresholdStroke = new SolidColorBrush(Color.FromArgb(100, 240, 82, 82));
    static readonly Brush CrosshairStroke = new SolidColorBrush(Color.FromArgb(88, 255, 255, 255));
    static readonly Brush AxisTextBrush = new SolidColorBrush(Color.FromArgb(118, 255, 255, 255));
    static readonly Brush CpuFill = CreateAreaGradient(Color.FromRgb(79, 156, 249));
    static readonly Brush MemFill = CreateAreaGradient(Color.FromRgb(52, 199, 137));
    static readonly Brush GpuFill = CreateAreaGradient(Color.FromRgb(245, 166, 35));

    static LinearGradientBrush CreateAreaGradient(Color c)
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(38, c.R, c.G, c.B), 0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(2, c.R, c.G, c.B), 1));
        g.Freeze();
        return g;
    }

    public MainWindow()
    {
        InitializeComponent();
        DesktopWindowHelper.AttachDesktopLayer(this, noActivate: false);
        LoadLayoutPrefs();
        WirePillWindow();
        ApplyBoardDockVisuals();
        InitTrayIcon();

        try
        {
            store = new HistoryStore();
            try { store.Thresholds = Thresholds.Load(); }
            catch (Exception ex) { Diagnostics.Log("threshold-load", ex); Status.Text = "提醒设置读取失败，已恢复默认值。"; }
            CpuThreshold.Text = store.Thresholds.Cpu.ToString();
            MemoryThreshold.Text = store.Thresholds.Memory.ToString();
            DiskThreshold.Text = store.Thresholds.DiskFree.ToString();
        }
        catch (Exception ex)
        {
            Diagnostics.Log("history-init", ex);
            Status.Text = "历史记录暂不可用：" + ex.Message;
        }

        sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        sampleTimer.Tick += async (_, _) => await RefreshAsync();
        sampleTimer.Start();
        _ = RefreshAsync();

        Loaded += async (_, _) =>
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            pillWindow.Configure(dockEdge, anchorRatio, isPositionLocked);
            pillWindow.Show();
            DesktopWindowHelper.SendToDesktopBottom(pillWindow);
            DesktopWindowHelper.SetCaptureExcluded(pillWindow, hideFromCapture);
            DesktopWindowHelper.SetCaptureExcluded(this, hideFromCapture);
            ApplyBoardDockVisuals();
            UpdatePinVisual();
            UpdateLockPosVisual();
            SyncSystemTogglesUi();
            try
            {
                bool? enabled = settings.Load();
                if (enabled == null)
                {
                    AiEnabled.IsChecked = false;
                    aiInitialized = true;
                    UpdateAi();
                    ExpandBoard(immediate: false);
                    ShowOnboardingOverlay();
                    return;
                }
                AiEnabled.IsChecked = enabled;
                aiInitialized = true;
                UpdateAi();
                if (isPinned) ExpandBoard(immediate: false);
                else Hide();
                if (enabled.Value) await ProbeAsync();
            }
            catch (Exception ex)
            {
                Diagnostics.Log("settings-load", ex);
                AiStatus.Text = "设置读取失败，AI 已默认关闭";
                aiInitialized = true;
                UpdateAi();
                if (!isPinned) Hide();
            }
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        sampleTimer.Stop();
        downloadCancellation?.Cancel();
        askCancellation?.Cancel();
        if (ready && !ai.UsingIsolatedRuntime) ai.UnloadModelFireAndForget();
        isolatedOllama.Dispose();
        collector.Dispose();
        try { pillWindow.Close(); } catch { }
        if (trayIcon != null) { trayIcon.Visible = false; trayIcon.Dispose(); trayIcon = null; }
        trayIconStream?.Dispose();
        base.OnClosed(e);
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            pillWindow.ApplyOrientationAndSnap();
            DesktopWindowHelper.SendToDesktopBottom(pillWindow);
            if (isExpanded)
            {
                expandedWidth = ClampWidth(expandedWidth);
                expandedHeight = ClampHeight(expandedHeight);
                ApplyExpandedBounds();
                DesktopWindowHelper.SendToDesktopBottom(this);
                DrawChart();
                DrawHistory();
            }
        });
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            collector.ResetDeltas();
            Dispatcher.BeginInvoke(() =>
            {
                pillWindow.ApplyOrientationAndSnap();
                DesktopWindowHelper.SendToDesktopBottom(pillWindow);
            });
        }
    }

    void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock)
        {
            isSessionLocked = true;
        }
        else if (e.Reason == SessionSwitchReason.SessionUnlock)
        {
            isSessionLocked = false;
            collector.ResetDeltas();
            Dispatcher.BeginInvoke(() =>
            {
                DesktopWindowHelper.SendToDesktopBottom(pillWindow);
                _ = RefreshAsync();
            });
        }
    }

    void WirePillWindow()
    {
        pillWindow.PillClicked += () =>
        {
            if (isExpanded) CollapseBoard();
            else ExpandBoard();
        };
        pillWindow.PillDragStarted += () =>
        {
            if (isExpanded) CollapseBoard(immediate: true);
        };
        pillWindow.PillDockChanged += (edge, ratio) =>
        {
            dockEdge = edge;
            anchorRatio = ratio;
            ApplyBoardDockVisuals();
            SaveLayoutPrefs();
        };
    }

    // =========================================================================
    // Top-Edge Glass Island: Hover Expand / Collapse, Resizing & Tray Icon
    // =========================================================================

    static string LayoutPrefsPath => Path.Combine(AppPaths.DataDirectory, "ui-layout.json");

    void LoadLayoutPrefs()
    {
        try
        {
            if (!File.Exists(LayoutPrefsPath)) return;
            var prefs = JsonSerializer.Deserialize<LayoutPrefs>(File.ReadAllText(LayoutPrefsPath));
            if (prefs == null) return;
            expandedWidth = ClampWidth(prefs.Width);
            expandedHeight = ClampHeight(prefs.Height);
            isPinned = prefs.Pinned;
            dockEdge = prefs.Edge;
            anchorRatio = Math.Clamp(prefs.AnchorRatio, 0.0, 1.0);
            isPositionLocked = prefs.PositionLocked;
            hideFromCapture = prefs.HideFromCapture;
            gameAutoPause = prefs.GameAutoPause;
        }
        catch (Exception) { }
    }

    void SaveLayoutPrefs()
    {
        try
        {
            File.WriteAllText(LayoutPrefsPath, JsonSerializer.Serialize(new LayoutPrefs(expandedWidth, expandedHeight, isPinned, dockEdge, anchorRatio, isPositionLocked, hideFromCapture, gameAutoPause)));
        }
        catch (Exception) { }
    }

    void SyncSystemTogglesUi()
    {
        prefsUiReady = false;
        bool autoStart = AutoStartManager.IsEnabled();
        AutoStartToggle.IsChecked = autoStart;
        HideFromCaptureToggle.IsChecked = hideFromCapture;
        if (trayAutoStartItem != null) trayAutoStartItem.Checked = autoStart;
        if (trayHideCaptureItem != null) trayHideCaptureItem.Checked = hideFromCapture;
        if (trayGamePauseItem != null) trayGamePauseItem.Checked = gameAutoPause;
        prefsUiReady = true;
    }

    void SetGameAutoPause(bool enabled)
    {
        gameAutoPause = enabled;
        if (!enabled && currentGameMode != GameModeState.Normal)
            ApplyGameModeTransition(GameModeState.Normal);
        SaveLayoutPrefs();
        SyncSystemTogglesUi();
        Status.Text = enabled ? "已开启游戏自动免打扰（防卡顿）" : "已关闭游戏自动免打扰";
    }

    void SetAutoStart(bool enabled)
    {
        try
        {
            AutoStartManager.SetEnabled(enabled);
            Status.Text = enabled ? "已开启开机自启动" : "已关闭开机自启动";
        }
        catch (Exception ex)
        {
            Diagnostics.Log("autostart-save", ex);
            Status.Text = "开机自启动设置失败：" + ex.Message;
        }
        SyncSystemTogglesUi();
    }

    void SetHideFromCapture(bool enabled)
    {
        hideFromCapture = enabled;
        DesktopWindowHelper.SetCaptureExcluded(this, enabled);
        DesktopWindowHelper.SetCaptureExcluded(pillWindow, enabled);
        SaveLayoutPrefs();
        SyncSystemTogglesUi();
        Status.Text = enabled ? "已开启截屏 / 录屏隐身" : "已允许截屏 / 录屏显示看板";
    }

    void AutoStartToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!prefsUiReady) return;
        SetAutoStart(AutoStartToggle.IsChecked == true);
    }

    void HideFromCapture_Changed(object sender, RoutedEventArgs e)
    {
        if (!prefsUiReady) return;
        SetHideFromCapture(HideFromCaptureToggle.IsChecked == true);
    }

    static double ClampWidth(double w) => Math.Clamp(w, MinExpandedWidth, Math.Max(MinExpandedWidth, SystemParameters.WorkArea.Width * 0.90));
    static double ClampHeight(double h) => Math.Clamp(h, MinExpandedHeight, Math.Max(MinExpandedHeight, SystemParameters.WorkArea.Height * 0.86));

    bool IsVerticalDock => dockEdge is DockEdge.Left or DockEdge.Right;

    Point GetCursorDip()
    {
        if (!GetCursorPos(out var pt)) return new Point(0, 0);
        var source = PresentationSource.FromVisual(this);
        double dpiX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
        double dpiY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;
        return new Point(pt.X * dpiX, pt.Y * dpiY);
    }

    void ApplyBoardDockVisuals()
    {
        switch (dockEdge)
        {
            case DockEdge.Top:
                ExpandedContainer.RenderTransformOrigin = new Point(0.5, 0);
                ResizeTopThumb.Visibility = Visibility.Collapsed;
                ResizeBottomThumb.Visibility = Visibility.Visible;
                ResizeLeftThumb.Visibility = Visibility.Visible;
                ResizeRightThumb.Visibility = Visibility.Visible;
                ResizeCornerThumb.Visibility = Visibility.Visible;
                BoardGrabber.VerticalAlignment = VerticalAlignment.Bottom;
                BoardGrabber.HorizontalAlignment = HorizontalAlignment.Center;
                BoardGrabber.Width = 40; BoardGrabber.Height = 3.5; BoardGrabber.Margin = new Thickness(0, 0, 0, 4);
                break;

            case DockEdge.Bottom:
                ExpandedContainer.RenderTransformOrigin = new Point(0.5, 1);
                ResizeTopThumb.Visibility = Visibility.Visible;
                ResizeBottomThumb.Visibility = Visibility.Collapsed;
                ResizeLeftThumb.Visibility = Visibility.Visible;
                ResizeRightThumb.Visibility = Visibility.Visible;
                ResizeCornerThumb.Visibility = Visibility.Collapsed;
                BoardGrabber.VerticalAlignment = VerticalAlignment.Top;
                BoardGrabber.HorizontalAlignment = HorizontalAlignment.Center;
                BoardGrabber.Width = 40; BoardGrabber.Height = 3.5; BoardGrabber.Margin = new Thickness(0, 4, 0, 0);
                break;

            case DockEdge.Left:
                ExpandedContainer.RenderTransformOrigin = new Point(0, 0.5);
                ResizeTopThumb.Visibility = Visibility.Visible;
                ResizeBottomThumb.Visibility = Visibility.Visible;
                ResizeLeftThumb.Visibility = Visibility.Collapsed;
                ResizeRightThumb.Visibility = Visibility.Visible;
                ResizeCornerThumb.Visibility = Visibility.Visible;
                BoardGrabber.VerticalAlignment = VerticalAlignment.Center;
                BoardGrabber.HorizontalAlignment = HorizontalAlignment.Right;
                BoardGrabber.Width = 3.5; BoardGrabber.Height = 40; BoardGrabber.Margin = new Thickness(0, 0, 4, 0);
                break;

            case DockEdge.Right:
                ExpandedContainer.RenderTransformOrigin = new Point(1, 0.5);
                ResizeTopThumb.Visibility = Visibility.Visible;
                ResizeBottomThumb.Visibility = Visibility.Visible;
                ResizeLeftThumb.Visibility = Visibility.Visible;
                ResizeRightThumb.Visibility = Visibility.Collapsed;
                ResizeCornerThumb.Visibility = Visibility.Collapsed;
                BoardGrabber.VerticalAlignment = VerticalAlignment.Center;
                BoardGrabber.HorizontalAlignment = HorizontalAlignment.Left;
                BoardGrabber.Width = 3.5; BoardGrabber.Height = 40; BoardGrabber.Margin = new Thickness(4, 0, 0, 0);
                break;
        }
    }

    void ApplyExpandedBounds()
    {
        var area = SystemParameters.WorkArea;
        Width = ClampWidth(expandedWidth);
        Height = ClampHeight(expandedHeight);

        if (!IsVerticalDock)
        {
            double pillCenterX = pillWindow.Left + pillWindow.Width / 2.0;
            Left = Math.Clamp(pillCenterX - Width / 2.0, area.Left, Math.Max(area.Left, area.Right - Width));
            Top = dockEdge == DockEdge.Top
                ? pillWindow.Top + pillWindow.Height - 4
                : pillWindow.Top - Height + 4;
        }
        else
        {
            double pillCenterY = pillWindow.Top + pillWindow.Height / 2.0;
            Top = Math.Clamp(pillCenterY - Height / 2.0, area.Top, Math.Max(area.Top, area.Bottom - Height));
            Left = dockEdge == DockEdge.Left
                ? pillWindow.Left + pillWindow.Width - 4
                : pillWindow.Left - Width + 4;
        }
        UpdateSizeHint();
    }

    bool IsCursorInsideEitherWindow(double margin = 12)
    {
        if (pillWindow.IsCursorInside(margin)) return true;
        if (!IsVisible) return false;
        Point pt = GetCursorDip();
        return pt.X >= Left - margin && pt.X <= Left + Width + margin &&
               pt.Y >= Top - margin && pt.Y <= Top + Height + margin;
    }

    bool CanAutoCollapse()
    {
        if (!isExpanded || isPinned || isModalOpen || isResizing || pillWindow.IsDragging) return false;
        if (SortBox.IsDropDownOpen) return false;
        if (IsCursorInsideEitherWindow(12)) return false;
        return true;
    }

    public void ExpandBoard(bool immediate = false)
    {
        if (isExpanded) return;
        isExpanded = true;

        ApplyBoardDockVisuals();
        ApplyExpandedBounds();

        ExpandedContainer.BeginAnimation(OpacityProperty, null);
        ExpandedContainer.Opacity = immediate ? 1 : 0;
        Show();
        DesktopWindowHelper.SendToDesktopBottom(this);
        DesktopWindowHelper.SendToDesktopBottom(pillWindow);
        DesktopWindowHelper.SetCaptureExcluded(this, hideFromCapture);
        pillWindow.UpdateChevron(true);

        double startX = dockEdge == DockEdge.Left ? -16 : (dockEdge == DockEdge.Right ? 16 : 0);
        double startY = dockEdge == DockEdge.Top ? -14 : (dockEdge == DockEdge.Bottom ? 14 : 0);

        if (immediate)
        {
            BoardScale.ScaleX = 1;
            BoardScale.ScaleY = 1;
            BoardSlide.X = 0;
            BoardSlide.Y = 0;
        }
        else
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ExpandedContainer.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210)) { EasingFunction = ease });
            BoardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
            BoardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
            BoardSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(startX, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
            BoardSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(startY, 0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        }

        if (latest != null) ApplyFullTelemetryToUi(latest);
        Dispatcher.BeginInvoke(() => { DrawChart(); DrawHistory(); }, DispatcherPriority.Loaded);
    }

    void CollapseBoard(bool immediate = false)
    {
        if (!isExpanded) return;
        isExpanded = false;
        pillWindow.UpdateChevron(false);

        if (immediate)
        {
            ExpandedContainer.BeginAnimation(OpacityProperty, null);
            ExpandedContainer.Opacity = 0;
            Hide();
            TrimIdleMemory();
            return;
        }

        double endX = dockEdge == DockEdge.Left ? -14 : (dockEdge == DockEdge.Right ? 14 : 0);
        double endY = dockEdge == DockEdge.Top ? -12 : (dockEdge == DockEdge.Bottom ? 12 : 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        fadeOut.Completed += (_, _) =>
        {
            if (!isExpanded)
            {
                Hide();
                TrimIdleMemory();
            }
        };
        ExpandedContainer.BeginAnimation(OpacityProperty, fadeOut);
        BoardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.97, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        BoardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.96, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        BoardSlide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, endX, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
        BoardSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, endY, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
    }

    void Window_Deactivated(object sender, EventArgs e)
    {
        if (CanAutoCollapse()) CollapseBoard();
    }

    void SetDockEdge(DockEdge edge)
    {
        dockEdge = edge;
        anchorRatio = 0.5;
        pillWindow.Configure(dockEdge, anchorRatio, isPositionLocked);
        ApplyBoardDockVisuals();
        if (isExpanded) ApplyExpandedBounds();
        SaveLayoutPrefs();
        Dispatcher.BeginInvoke(() => { DrawChart(); DrawHistory(); }, DispatcherPriority.Loaded);
    }

    void CollapseNow_Click(object sender, RoutedEventArgs e)
    {
        isPinned = false;
        UpdatePinVisual();
        SaveLayoutPrefs();
        CollapseBoard();
    }

    void LockPosButton_Click(object sender, RoutedEventArgs e)
    {
        isPositionLocked = !isPositionLocked;
        pillWindow.SetPositionLocked(isPositionLocked);
        UpdateLockPosVisual();
        SaveLayoutPrefs();
        Status.Text = isPositionLocked ? "胶囊位置已锁定，无法拖动" : "胶囊位置已解锁，可按住胶囊自由拖至四边";
    }

    void UpdateLockPosVisual()
    {
        LockPosIcon.Text = isPositionLocked ? "\uE72E" : "\uE785";
        LockPosIcon.Foreground = isPositionLocked
            ? (Brush)FindResource("SignalOrangeBrush")
            : (Brush)FindResource("TextSecondaryBrush");
        LockPosButton.ToolTip = isPositionLocked ? "胶囊位置已锁定（点击解锁拖动）" : "锁定胶囊位置（防止误拖）";
    }

    void PinButton_Click(object sender, RoutedEventArgs e)
    {
        isPinned = !isPinned;
        UpdatePinVisual();
        SaveLayoutPrefs();
        if (isPinned && !isExpanded) ExpandBoard();
    }

    void UpdatePinVisual()
    {
        PinIcon.Foreground = isPinned
            ? (Brush)FindResource("AccentBlueBrush")
            : (Brush)FindResource("TextSecondaryBrush");
        PinButton.ToolTip = isPinned ? "已固定展开（点击外部不自动收起）" : "固定展开（点击外部也不收起）";
    }

    void SizeCycle_Click(object sender, RoutedEventArgs e)
    {
        (double w, double h, string label)[] presets =
        {
            (780, 480, "紧凑"),
            (880, 540, "标准"),
            (1080, 660, "宽屏")
        };
        sizePresetIndex = (sizePresetIndex + 1) % presets.Length;
        var p = presets[sizePresetIndex];
        expandedWidth = ClampWidth(p.w);
        expandedHeight = ClampHeight(p.h);
        if (isExpanded)
        {
            ApplyExpandedBounds();
            Dispatcher.BeginInvoke(() => { DrawChart(); DrawHistory(); }, DispatcherPriority.Loaded);
        }
        Status.Text = $"已切换为{p.label}尺寸（{(int)expandedWidth} × {(int)expandedHeight}）";
        SaveLayoutPrefs();
    }

    void UpdateSizeHint() => SizeHintText.Text = $"{(int)expandedWidth} × {(int)expandedHeight} · 仅本地读取";

    void ResizeLeft_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isExpanded) return;
        isResizing = true;
        double delta = dockEdge == DockEdge.Right ? -e.HorizontalChange : -e.HorizontalChange * 2;
        expandedWidth = ClampWidth(expandedWidth + delta);
        ApplyExpandedBounds();
    }

    void ResizeRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isExpanded) return;
        isResizing = true;
        double delta = dockEdge == DockEdge.Left ? e.HorizontalChange : e.HorizontalChange * 2;
        expandedWidth = ClampWidth(expandedWidth + delta);
        ApplyExpandedBounds();
    }

    void ResizeTop_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isExpanded) return;
        isResizing = true;
        double delta = dockEdge == DockEdge.Bottom ? -e.VerticalChange : -e.VerticalChange * 2;
        expandedHeight = ClampHeight(expandedHeight + delta);
        ApplyExpandedBounds();
    }

    void ResizeBottom_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isExpanded) return;
        isResizing = true;
        double delta = dockEdge == DockEdge.Top ? e.VerticalChange : e.VerticalChange * 2;
        expandedHeight = ClampHeight(expandedHeight + delta);
        ApplyExpandedBounds();
    }

    void ResizeBottomRight_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (!isExpanded) return;
        isResizing = true;
        double dx = dockEdge == DockEdge.Left ? e.HorizontalChange : e.HorizontalChange * 2;
        double dy = dockEdge == DockEdge.Top ? e.VerticalChange : e.VerticalChange * 2;
        expandedWidth = ClampWidth(expandedWidth + dx);
        expandedHeight = ClampHeight(expandedHeight + dy);
        ApplyExpandedBounds();
    }

    void Resize_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        isResizing = false;
        SaveLayoutPrefs();
        DrawChart();
        DrawHistory();
    }

    void InitTrayIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AeroMonitor.ico"));
            if (info != null) trayIconStream = info.Stream;
            trayIcon = new WinForms.NotifyIcon
            {
                Icon = trayIconStream != null ? new GdiIcon(trayIconStream) : System.Drawing.SystemIcons.Application,
                Text = "AeroMonitor · 液态玻璃看板",
                Visible = true
            };
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("展开 / 收起看板", null, (_, _) => Dispatcher.BeginInvoke(() => { if (isExpanded) CollapseBoard(); else ExpandBoard(); }));
            menu.Items.Add("切换固定展开", null, (_, _) => Dispatcher.BeginInvoke(() => PinButton_Click(this, new RoutedEventArgs())));
            menu.Items.Add("锁定 / 解锁胶囊位置", null, (_, _) => Dispatcher.BeginInvoke(() => LockPosButton_Click(this, new RoutedEventArgs())));
            menu.Items.Add(new WinForms.ToolStripSeparator());

            trayAutoStartItem = new WinForms.ToolStripMenuItem("开机自启动") { CheckOnClick = false, Checked = AutoStartManager.IsEnabled() };
            trayAutoStartItem.Click += (_, _) => Dispatcher.BeginInvoke(() => SetAutoStart(!AutoStartManager.IsEnabled()));
            menu.Items.Add(trayAutoStartItem);

            trayHideCaptureItem = new WinForms.ToolStripMenuItem("截屏 / 录屏时隐藏") { CheckOnClick = false, Checked = hideFromCapture };
            trayHideCaptureItem.Click += (_, _) => Dispatcher.BeginInvoke(() => SetHideFromCapture(!hideFromCapture));
            menu.Items.Add(trayHideCaptureItem);

            trayGamePauseItem = new WinForms.ToolStripMenuItem("游戏自动免打扰（防卡顿）") { CheckOnClick = false, Checked = gameAutoPause };
            trayGamePauseItem.Click += (_, _) => Dispatcher.BeginInvoke(() => SetGameAutoPause(!gameAutoPause));
            menu.Items.Add(trayGamePauseItem);

            var edgeMenu = new WinForms.ToolStripMenuItem("停靠位置");
            edgeMenu.DropDownItems.Add("顶部（居中）", null, (_, _) => Dispatcher.BeginInvoke(() => SetDockEdge(DockEdge.Top)));
            edgeMenu.DropDownItems.Add("底部（居中）", null, (_, _) => Dispatcher.BeginInvoke(() => SetDockEdge(DockEdge.Bottom)));
            edgeMenu.DropDownItems.Add("左侧（竖向）", null, (_, _) => Dispatcher.BeginInvoke(() => SetDockEdge(DockEdge.Left)));
            edgeMenu.DropDownItems.Add("右侧（竖向）", null, (_, _) => Dispatcher.BeginInvoke(() => SetDockEdge(DockEdge.Right)));
            menu.Items.Add(edgeMenu);

            menu.Items.Add("重置默认尺寸", null, (_, _) => Dispatcher.BeginInvoke(() =>
            {
                expandedWidth = 880;
                expandedHeight = 540;
                anchorRatio = 0.5;
                pillWindow.Configure(dockEdge, anchorRatio, isPositionLocked);
                SaveLayoutPrefs();
                if (isExpanded) ApplyExpandedBounds();
            }));
            menu.Items.Add(new WinForms.ToolStripSeparator());
            menu.Items.Add("退出 AeroMonitor", null, (_, _) => Dispatcher.BeginInvoke(Close));
            trayIcon.ContextMenuStrip = menu;
            trayIcon.MouseClick += (_, args) =>
            {
                if (args.Button == WinForms.MouseButtons.Left)
                    Dispatcher.BeginInvoke(() => { if (isExpanded) CollapseBoard(); else ExpandBoard(); });
            };
        }
        catch (Exception ex) { Diagnostics.Log("tray-init", ex); }
    }

    // =========================================================================
    // Page Navigation & Onboarding
    // =========================================================================

    void SwitchPage(Button activeBtn, UIElement activePage)
    {
        NavOverviewBtn.Tag = NavProcessesBtn.Tag = NavHistoryBtn.Tag = NavAiBtn.Tag = null;
        activeBtn.Tag = "Active";

        PageOverview.Visibility = Visibility.Collapsed;
        PageProcesses.Visibility = Visibility.Collapsed;
        PageHistory.Visibility = Visibility.Collapsed;
        PageAi.Visibility = Visibility.Collapsed;
        activePage.Visibility = Visibility.Visible;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        PageHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        PageSlideY.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease });
    }

    void NavOverview_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage(NavOverviewBtn, PageOverview);
        Dispatcher.BeginInvoke(DrawChart, DispatcherPriority.Loaded);
    }

    void NavProcesses_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage(NavProcessesBtn, PageProcesses);
        UpdateProcesses();
        if (currentGameMode == GameModeState.Normal)
            _ = RefreshAsync();
    }

    void NavHistory_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage(NavHistoryBtn, PageHistory);
        Dispatcher.BeginInvoke(DrawHistory, DispatcherPriority.Loaded);
    }

    void NavAi_Click(object sender, RoutedEventArgs e)
    {
        SwitchPage(NavAiBtn, PageAi);
        if (ready && !warmedUp && !busy)
        {
            warmedUp = true;
            _ = ai.WarmUpAsync();
        }
    }

    void ToggleModelDrawer_Click(object sender, RoutedEventArgs e)
    {
        bool open = ModelSetupDrawer.Visibility == Visibility.Visible;
        ModelSetupDrawer.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        ModelDrawerToggleBtn.Content = open ? "模型管理 ▾" : "模型管理 ▴";
    }

    void ShowOnboardingOverlay()
    {
        isModalOpen = true;
        AiOnboardingOverlay.Visibility = Visibility.Visible;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AiOnboardingOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
        OnboardingScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.95, 1.0, TimeSpan.FromMilliseconds(240)) { EasingFunction = ease });
    }

    async Task CompleteOnboardingAsync(bool enableAi)
    {
        isModalOpen = false;
        AiOnboardingOverlay.Visibility = Visibility.Collapsed;
        try { settings.Save(enableAi); }
        catch (Exception ex) { Diagnostics.Log("settings-save", ex); Status.Text = "设置保存失败：" + ex.Message; }
        aiInitialized = false;
        AiEnabled.IsChecked = enableAi;
        aiInitialized = true;
        ready = false;
        UpdateAi();
        if (enableAi) await ProbeAsync();
    }

    async void OnboardingYes_Click(object sender, RoutedEventArgs e) => await CompleteOnboardingAsync(true);
    async void OnboardingNo_Click(object sender, RoutedEventArgs e) => await CompleteOnboardingAsync(false);

    // =========================================================================
    // Background Telemetry Refresh & Charts (Ultra-Light When Collapsed)
    // =========================================================================

    static string FormatBytes(long bytes)
    {
        if (bytes >= 1073741824L) return $"{bytes / 1073741824.0:F2} GB";
        if (bytes >= 1048576L) return $"{bytes / 1048576.0:F1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }

    static void SetBarPercent(Border bar, double percent, bool animate = true)
    {
        if (bar.Parent is FrameworkElement host && host.ActualWidth > 0)
        {
            double target = Math.Clamp(percent / 100.0, 0, 1) * host.ActualWidth;
            if (!animate)
            {
                bar.BeginAnimation(WidthProperty, null);
                bar.Width = target;
                return;
            }
            double current = double.IsNaN(bar.Width) ? 0 : bar.Width;
            bar.BeginAnimation(WidthProperty, new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(260))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        }
    }

    void TrimIdleMemory()
    {
        if (currentGameMode != GameModeState.Normal) return;
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
            using var proc = System.Diagnostics.Process.GetCurrentProcess();
            SetProcessWorkingSetSize(proc.Handle, (IntPtr)(-1), (IntPtr)(-1));
        }
        catch (Exception) { }
    }

    void ApplyGameModeTransition(GameModeState nextMode)
    {
        GameModeState prev = currentGameMode;
        currentGameMode = nextMode;

        sampleTimer.Interval = nextMode switch
        {
            GameModeState.GameOccluded => TimeSpan.FromSeconds(3),
            GameModeState.GameVisible => TimeSpan.FromSeconds(2),
            _ => TimeSpan.FromSeconds(1)
        };

        ProcessPerformanceHelper.ApplyBackgroundEfficiency(gameMode: nextMode != GameModeState.Normal);

        if (trayIcon != null)
        {
            trayIcon.Text = nextMode switch
            {
                GameModeState.GameOccluded => "AeroMonitor · 游戏免打扰（已暂停采样）",
                GameModeState.GameVisible => "AeroMonitor · 游戏低开销模式",
                _ => "AeroMonitor · 液态玻璃看板"
            };
        }

        // Release idle AI model VRAM when entering a game so the game gets 100% VRAM
        if (nextMode != GameModeState.Normal && prev == GameModeState.Normal && warmedUp && !ai.IsGenerating && !busy)
        {
            warmedUp = false;
            ai.UnloadModelFireAndForget();
        }

        // Reset collector delta baselines when returning from a full occluded pause
        if (nextMode == GameModeState.Normal && prev == GameModeState.GameOccluded)
        {
            collector.ResetDeltas();
        }
    }

    async Task RefreshAsync()
    {
        if (isCapturing || isSessionLocked) return;
        isCapturing = true;
        try
        {
            GameModeState nextMode = gameAutoPause
                ? GameModeDetector.Detect(pillWindow.NativeHandle)
                : GameModeState.Normal;
            if (nextMode != currentGameMode)
                ApplyGameModeTransition(nextMode);

            // Fullscreen / borderless game completely covers AeroMonitor's monitor:
            // pause all NVML, PDH, NIC, process, disk I/O, and WPF repaints for zero stutter.
            if (currentGameMode == GameModeState.GameOccluded)
                return;

            bool gameSafe = currentGameMode == GameModeState.GameVisible;
            bool needDetailed = isExpanded && !gameSafe;
            bool needProcesses = !gameSafe && (
                (isExpanded && (PageProcesses.Visibility == Visibility.Visible || PageAi.Visibility == Visibility.Visible))
                || !collectorHasCapturedOnce);

            var (snap, warningText, recordError) = await Task.Run(() =>
            {
                Snapshot captured = collector.Capture(
                    includeProcesses: needProcesses,
                    includeDetailed: needDetailed,
                    includeGpu: true,
                    gameSafe: gameSafe);
                string warn = string.Empty;
                string? err = null;
                if (store != null && !gameSafe)
                {
                    try { warn = store.Record(captured); }
                    catch (Exception ex) { err = ex.Message; }
                }
                return (captured, warn, err);
            });

            collectorHasCapturedOnce = true;
            latest = snap;
            history.Add(snap);
            if (history.Count > 120) history.RemoveAt(0);

            if (recordError != null)
                Status.Text = "历史记录保存失败：" + recordError;

            GpuSample gpu = snap.Gpu ?? GpuSample.Unavailable;
            double downMb = snap.Download / 1048576.0;
            bool hasWarning = !string.IsNullOrWhiteSpace(warningText);
            pillWindow.UpdateTelemetry(snap.Cpu, snap.MemoryPercent, gpu.Available, gpu.Utilization, downMb, hasWarning);

            // Skip heavy chart/table/DOM updates while collapsed for near-zero idle footprint
            if (!isExpanded) return;

            ApplyFullTelemetryToUi(snap, warningText, animateBars: !gameSafe);

            tickCounter++;
            if (!gameSafe && AiEnabled.IsChecked == true && ready && tickCounter % 3 == 0)
                runningModels = await ai.GetRunningModelsAsync();
            else if (AiEnabled.IsChecked != true)
                runningModels.Clear();

            UpdateModelSensingBar(snap, gpu);
        }
        catch (Exception ex) { Status.Text = "数据读取失败：" + ex.Message; }
        finally { isCapturing = false; }
    }

    void ApplyFullTelemetryToUi(Snapshot snap, string? warningText = null, bool animateBars = true)
    {
        double memUsedGb = snap.MemoryUsed / 1073741824.0;
        double memTotalGb = snap.MemoryTotal / 1073741824.0;
        double diskFreeGb = snap.DiskFree / 1073741824.0;
        double diskTotalGb = snap.DiskTotal / 1073741824.0;
        double diskUsedPct = snap.DiskTotal > 0 ? Math.Clamp((1.0 - snap.DiskFree / (double)snap.DiskTotal) * 100.0, 0, 100) : 0;
        double diskReadMb = snap.DiskRead / 1048576.0;
        double diskWriteMb = snap.DiskWrite / 1048576.0;
        double downMb = snap.Download / 1048576.0;
        double upMb = snap.Upload / 1048576.0;
        GpuSample gpu = snap.Gpu ?? GpuSample.Unavailable;

        CpuValueText.Text = $"{snap.Cpu:F1}%";
        MemValueText.Text = $"{snap.MemoryPercent:F1}%";
        MemSubText.Text = $"{memUsedGb:F1} / {memTotalGb:F1} GB";
        DiskValueText.Text = $"剩 {diskFreeGb:F1} GB";
        DiskPercentBadge.Text = $"已用 {diskUsedPct:F0}%";
        DiskSubText.Text = $"共 {diskTotalGb:F1} GB";
        NetDownText.Text = $"↓ {downMb:F2} MB/s";
        NetUpText.Text = $"↑ {upMb:F2} MB/s";
        IoSubText.Text = $"{diskReadMb:F1} / {diskWriteMb:F1} MB/s";

        if (gpu.Available)
        {
            double vramUsedGb = gpu.MemoryUsed / 1073741824.0;
            double vramTotalGb = gpu.MemoryTotal / 1073741824.0;
            GpuValueText.Text = $"{gpu.Utilization:F0}%";
            GpuTempBadge.Text = $"{gpu.TemperatureC:F0}°C · {gpu.PowerWatts:F0}W";
            GpuSubText.Text = $"显存 {vramUsedGb:F1}/{vramTotalGb:F1} GB";
            SetBarPercent(GpuCardBar, gpu.Utilization, animateBars);
            LegendGpuPill.Visibility = Visibility.Visible;
            LegendGpuText.Text = $"GPU {gpu.Utilization:F0}%";
        }
        else
        {
            GpuValueText.Text = "--";
            GpuTempBadge.Text = "不可用";
            GpuSubText.Text = "未检测到 NVIDIA GPU";
            SetBarPercent(GpuCardBar, 0, animateBars);
            LegendGpuPill.Visibility = Visibility.Collapsed;
        }

        LegendCpuText.Text = $"CPU {snap.Cpu:F1}%";
        LegendMemText.Text = $"内存 {snap.MemoryPercent:F1}%";

        SetBarPercent(CpuCardBar, snap.Cpu, animateBars);
        SetBarPercent(MemCardBar, snap.MemoryPercent, animateBars);
        SetBarPercent(DiskCardBar, diskUsedPct, animateBars);

        // Dynamic semantic bar coloring on high pressure (ui-ux-pro-max)
        double cpuWarn = store?.Thresholds.Cpu ?? 90;
        double memWarn = store?.Thresholds.Memory ?? 90;
        CpuCardBar.Background = snap.Cpu >= cpuWarn ? (Brush)FindResource("SignalRedBrush")
            : snap.Cpu >= 75 ? (Brush)FindResource("SignalOrangeBrush")
            : (Brush)FindResource("AccentBlueBrush");
        MemCardBar.Background = snap.MemoryPercent >= memWarn ? (Brush)FindResource("SignalRedBrush")
            : snap.MemoryPercent >= 80 ? (Brush)FindResource("SignalOrangeBrush")
            : (Brush)FindResource("SignalGreenBrush");

        Metrics.Text = $"CPU {snap.Cpu:F1}% | 内存 {snap.MemoryPercent:F1}% ({memUsedGb:F1}/{memTotalGb:F1} GB) | 系统盘剩 {diskFreeGb:F1}/{diskTotalGb:F1} GB | 读写 {diskReadMb:F2}/{diskWriteMb:F2} MB/s | 网速 {downMb:F2}/{upMb:F2} MB/s";

        if (PageProcesses.Visibility == Visibility.Visible) UpdateProcesses();
        if (PageOverview.Visibility == Visibility.Visible && !chartPaused) DrawChart();

        if (warningText != null)
        {
            Warnings.Text = warningText;
            bool hasWarning = !string.IsNullOrWhiteSpace(warningText);
            WarningsBanner.Visibility = hasWarning ? Visibility.Visible : Visibility.Collapsed;
            HealthBadge.Visibility = hasWarning ? Visibility.Visible : Visibility.Collapsed;
            HealthBadge.Background = (Brush)FindResource("SignalRedTintBrush");
            HealthDot.Fill = (Brush)FindResource("SignalRedBrush");
            HealthBadgeText.Foreground = (Brush)FindResource("SignalRedBrush");
            HealthBadgeText.Text = "负载偏高";
        }

        if (store != null)
        {
            var events = store.GetEventsSnapshot();
            int eventCount = events.Count;
            NavEventBadge.Visibility = eventCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            NavEventCount.Text = eventCount > 99 ? "99+" : eventCount.ToString();
            EventsText.Text = eventCount > 0
                ? string.Join("\n", events.TakeLast(10).Reverse().Select(x => $"{x.Time:g}   {x.Message}"))
                : "暂无异常提醒";
            if (PageHistory.Visibility == Visibility.Visible) DrawHistory();
        }
    }

    void DrawGridAndAxis(Canvas canvas, double w, double h)
    {
        foreach (int pct in new[] { 25, 50, 75 })
        {
            double y = h * (1.0 - pct / 100.0);
            canvas.Children.Add(new Line
            {
                X1 = 0, Y1 = y, X2 = w, Y2 = y,
                Stroke = GridStroke, StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 3, 4 }
            });
            var label = new TextBlock { Text = $"{pct}%", FontSize = 10, Foreground = AxisTextBrush };
            Canvas.SetLeft(label, 4);
            Canvas.SetTop(label, Math.Max(0, y - 14));
            canvas.Children.Add(label);
        }

        // Draw subtle CPU alert threshold reference line
        double cpuLimit = store?.Thresholds.Cpu ?? 90;
        if (cpuLimit is > 5 and < 99)
        {
            double ty = h * (1.0 - cpuLimit / 100.0);
            canvas.Children.Add(new Line
            {
                X1 = 0, Y1 = ty, X2 = w, Y2 = ty,
                Stroke = ThresholdStroke, StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 5, 4 }
            });
            var tLabel = new TextBlock { Text = $"警戒 {cpuLimit:F0}%", FontSize = 9.5, Foreground = ThresholdStroke };
            Canvas.SetRight(tLabel, 4);
            Canvas.SetTop(tLabel, Math.Max(0, ty - 13));
            canvas.Children.Add(tLabel);
        }
    }

    static void AddEndpointPulse(Canvas canvas, Point pt, Brush brush)
    {
        var halo = new Ellipse { Width = 12, Height = 12, Fill = brush, Opacity = 0.28, IsHitTestVisible = false };
        Canvas.SetLeft(halo, pt.X - 6);
        Canvas.SetTop(halo, pt.Y - 6);
        canvas.Children.Add(halo);

        var dot = new Ellipse { Width = 5.5, Height = 5.5, Fill = brush, IsHitTestVisible = false };
        Canvas.SetLeft(dot, pt.X - 2.75);
        Canvas.SetTop(dot, pt.Y - 2.75);
        canvas.Children.Add(dot);
    }

    static void AddSmoothSeries(Canvas canvas, List<Point> pts, double h, Brush stroke, Brush fill)
    {
        if (pts.Count < 2) return;
        var poly = new Polygon { Fill = fill, IsHitTestVisible = false };
        poly.Points.Add(new Point(pts[0].X, h));
        foreach (var pt in pts) poly.Points.Add(pt);
        poly.Points.Add(new Point(pts[^1].X, h));
        canvas.Children.Add(poly);

        var line = new Polyline
        {
            Stroke = stroke,
            StrokeThickness = 2,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
        foreach (var pt in pts) line.Points.Add(pt);
        canvas.Children.Add(line);
    }

    void DrawChart()
    {
        if (Chart == null || Chart.ActualWidth <= 0 || Chart.ActualHeight <= 0) return;
        double w = Chart.ActualWidth;
        double h = Chart.ActualHeight;
        Chart.Children.Clear();
        DrawGridAndAxis(Chart, w, h);
        if (history.Count < 2) return;

        var memPts = new List<Point>(history.Count);
        var cpuPts = new List<Point>(history.Count);
        var gpuPts = new List<Point>(history.Count);
        bool hasGpu = history.Any(x => x.Gpu is { Available: true });
        for (int i = 0; i < history.Count; i++)
        {
            double x = i * w / 119.0;
            memPts.Add(new Point(x, h * (1.0 - Math.Clamp(history[i].MemoryPercent, 0, 100) / 100.0)));
            cpuPts.Add(new Point(x, h * (1.0 - Math.Clamp(history[i].Cpu, 0, 100) / 100.0)));
            if (hasGpu)
                gpuPts.Add(new Point(x, h * (1.0 - Math.Clamp(history[i].Gpu?.Utilization ?? 0, 0, 100) / 100.0)));
        }
        AddSmoothSeries(Chart, memPts, h, MemStroke, MemFill);
        if (hasGpu) AddSmoothSeries(Chart, gpuPts, h, GpuStroke, GpuFill);
        AddSmoothSeries(Chart, cpuPts, h, CpuStroke, CpuFill);

        // Live streaming endpoint pulses
        AddEndpointPulse(Chart, memPts[^1], MemStroke);
        if (hasGpu && gpuPts.Count > 0) AddEndpointPulse(Chart, gpuPts[^1], GpuStroke);
        AddEndpointPulse(Chart, cpuPts[^1], CpuStroke);

        // Interactive hover crosshair overlay
        if (chartHoverIndex is int idx && idx >= 0 && idx < history.Count)
        {
            double hx = idx * w / 119.0;
            Chart.Children.Add(new Line
            {
                X1 = hx, Y1 = 0, X2 = hx, Y2 = h,
                Stroke = CrosshairStroke, StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 3 },
                IsHitTestVisible = false
            });
            AddEndpointPulse(Chart, cpuPts[idx], CpuStroke);
            AddEndpointPulse(Chart, memPts[idx], MemStroke);
        }
    }

    void Chart_MouseMove(object sender, MouseEventArgs e)
    {
        if (history.Count < 2 || Chart.ActualWidth <= 0) return;
        Point pos = e.GetPosition(Chart);
        int idx = Math.Clamp((int)Math.Round(pos.X / Chart.ActualWidth * 119.0), 0, history.Count - 1);
        chartHoverIndex = idx;
        var s = history[idx];
        string gpuTip = s.Gpu is { Available: true } g ? $"  ·  GPU {g.Utilization:F0}%" : "";
        ChartHoverText.Text = $"{s.Time:HH:mm:ss}   CPU {s.Cpu:F1}%  ·  内存 {s.MemoryPercent:F1}%{gpuTip}";
        ChartHoverTip.Visibility = Visibility.Visible;

        double tipX = Math.Clamp(pos.X + 12, 6, Math.Max(6, Chart.ActualWidth - 260));
        double tipY = Math.Clamp(pos.Y - 34, 4, Math.Max(4, Chart.ActualHeight - 32));
        ChartHoverTip.Margin = new Thickness(tipX, tipY, 0, 0);
        DrawChart();
    }

    void Chart_MouseLeave(object sender, MouseEventArgs e)
    {
        chartHoverIndex = null;
        ChartHoverTip.Visibility = Visibility.Collapsed;
        DrawChart();
    }

    void PauseChart_Click(object sender, RoutedEventArgs e)
    {
        chartPaused = !chartPaused;
        PauseChartBtn.Content = chartPaused ? "继续" : "暂停";
        if (!chartPaused) DrawChart();
    }

    void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && isExpanded && !isModalOpen && !isPinned)
        {
            CollapseBoard();
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control && isExpanded)
        {
            switch (e.Key)
            {
                case Key.D1: NavOverview_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.D2: NavProcesses_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.D3: NavHistory_Click(this, new RoutedEventArgs()); e.Handled = true; break;
                case Key.D4: NavAi_Click(this, new RoutedEventArgs()); e.Handled = true; break;
            }
        }
    }

    void DrawHistory()
    {
        if (store == null || HistoryChart == null || HistoryChart.ActualWidth <= 0 || HistoryChart.ActualHeight <= 0) return;
        double w = HistoryChart.ActualWidth;
        double h = HistoryChart.ActualHeight;
        HistoryChart.Children.Clear();
        DrawGridAndAxis(HistoryChart, w, h);
        var points = store.GetPointsSnapshot();
        if (points.Count < 2) return;

        DateTime cutoff = DateTime.Now.AddHours(-24);
        var memPts = new List<Point>(points.Count);
        var cpuPts = new List<Point>(points.Count);
        var gpuPts = new List<Point>(points.Count);
        bool hasGpu = points.Any(p => p.Gpu.HasValue);
        foreach (var p in points)
        {
            double x = Math.Clamp((p.Time - cutoff).TotalHours / 24.0 * w, 0, w);
            memPts.Add(new Point(x, h * (1.0 - Math.Clamp(p.Memory, 0, 100) / 100.0)));
            cpuPts.Add(new Point(x, h * (1.0 - Math.Clamp(p.Cpu, 0, 100) / 100.0)));
            if (hasGpu && p.Gpu.HasValue)
                gpuPts.Add(new Point(x, h * (1.0 - Math.Clamp(p.Gpu.Value, 0, 100) / 100.0)));
        }
        AddSmoothSeries(HistoryChart, memPts, h, MemStroke, MemFill);
        if (gpuPts.Count >= 2) AddSmoothSeries(HistoryChart, gpuPts, h, GpuStroke, GpuFill);
        AddSmoothSeries(HistoryChart, cpuPts, h, CpuStroke, CpuFill);
    }

    void UpdateModelSensingBar(Snapshot snap, GpuSample gpu)
    {
        if (AiEnabled.IsChecked != true) ModelLoadedText.Text = "AI 已关闭";
        else if (runningModels.Count > 0) ModelLoadedText.Text = string.Join(", ", runningModels.Select(m => m.Name));
        else ModelLoadedText.Text = ready ? "空闲（按需加载）" : "未连接";

        ModelProcessText.Text = snap.OllamaProcessCount > 0
            ? $"内存 {FormatBytes(snap.OllamaMemory)} · CPU {snap.OllamaCpu:F1}%"
            : "未运行";

        long psVram = runningModels.Sum(m => m.SizeVramBytes);
        if (psVram > 0) ModelVramText.Text = $"模型显存 {FormatBytes(psVram)}";
        else if (gpu.Available) ModelVramText.Text = $"显卡 {gpu.MemoryUsed / 1073741824.0:F1}/{gpu.MemoryTotal / 1073741824.0:F1} GB";
        else ModelVramText.Text = "不可用";

        if (ai.IsGenerating)
            ModelLatencyText.Text = ai.LastFirstTokenMs is long ttft ? $"生成中 (首字 {ttft / 1000.0:F1}s)" : "思考中…";
        else if (ai.LastLatencyMs is long ms)
            ModelLatencyText.Text = ai.LastFirstTokenMs is long ttft ? $"首字 {ttft / 1000.0:F1}s · 共 {ms / 1000.0:F1}s" : $"上次 {ms / 1000.0:F1}s";
        else
            ModelLatencyText.Text = "尚未提问";
    }

    void UpdateProcesses()
    {
        if (latest == null || SortBox == null || Processes == null) return;
        var sorted = SortBox.SelectedIndex == 1
            ? latest.Processes.OrderByDescending(p => p.Memory)
            : latest.Processes.OrderByDescending(p => p.Cpu);
        Processes.ItemsSource = sorted.Take(10)
            .Select(p => new ProcessRow(p.Name, p.Pid, p.Cpu, p.Memory, FormatBytes(p.Memory), Math.Clamp(p.Cpu / 100.0, 0, 1) * 76.0))
            .ToList();
    }

    void SortBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateProcesses();
    void Chart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawChart();
    void HistoryChart_SizeChanged(object sender, SizeChangedEventArgs e) => DrawHistory();

    // =========================================================================
    // Thresholds, Isolated Ollama, GGUF Import, Cache Cleanup & Streaming AI
    // =========================================================================

    void SaveThresholds_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (store == null) throw new InvalidOperationException("历史存储不可用");
            var t = new Thresholds
            {
                Cpu = double.Parse(CpuThreshold.Text),
                Memory = double.Parse(MemoryThreshold.Text),
                DiskFree = double.Parse(DiskThreshold.Text)
            };
            t.Save();
            store.Thresholds = t;
            Status.Text = "提醒设置已保存。";
        }
        catch (Exception ex) { Diagnostics.Log("threshold-save", ex); Status.Text = "保存失败：" + ex.Message; }
    }

    void UpdateAi()
    {
        bool enabled = AiEnabled.IsChecked == true;
        ProbeButton.IsEnabled = SetupButton.IsEnabled = DownloadButton.IsEnabled = DownloadUrl.IsEnabled = DownloadHash.IsEnabled = enabled && !busy;
        ClearCacheButton.IsEnabled = !busy;
        WhyButton.IsEnabled = ReportButton.IsEnabled = AskButton.IsEnabled = Question.IsEnabled = enabled && ready && !busy;

        Brush dotBrush = enabled
            ? (ready ? (Brush)FindResource("SignalGreenBrush") : (Brush)FindResource("SignalOrangeBrush"))
            : new SolidColorBrush(Color.FromRgb(82, 82, 91));
        NavAiDot.Fill = dotBrush;
        AiHeaderDot.Fill = dotBrush;

        if (!enabled)
        {
            downloadCancellation?.Cancel();
            askCancellation?.Cancel();
            if (warmedUp && !ai.UsingIsolatedRuntime) ai.UnloadModelFireAndForget();
            warmedUp = false;
            _ = Task.Run(() => isolatedOllama.Stop());
            AiStatus.Text = "AI 助手已关闭";
        }
    }

    async Task TryAutoRegisterAndProbeAsync(string ggufPath)
    {
        if (!isolatedOllama.HasBundledRuntime)
        {
            AiStatus.Text = "模型文件已保存（未检测到内置 Ollama 运行时，尚未自动注册）";
            return;
        }

        AiStatus.Text = "正在启动内置 AI 引擎并注册模型，请稍候…";
        await isolatedOllama.RegisterGgufAsync(ggufPath, "qwen-heretic");
        ai.UseEndpoint(IsolatedOllamaManager.IsolatedUri);
        ready = await ai.HasModelAsync(IsolatedOllamaManager.IsolatedUri);
        if (ready)
        {
            TryDeleteStagingFile(ggufPath);
            IsolatedOllamaManager.CleanTempDirectory();
            AiStatus.Text = "模型注册成功并已清理中转文件，内置 AI 已就绪（端口 11435）";
        }
        else
        {
            AiStatus.Text = "模型注册完成但未在列表中找到，请点「刷新连接」重试";
        }
    }

    static void TryDeleteStagingFile(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string modelsDir = Path.GetFullPath(AppPaths.ModelsDirectory);
            if (full.StartsWith(modelsDir, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
                File.Delete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        long freed = IsolatedOllamaManager.CleanTempDirectory();
        string modelsDir = AppPaths.ModelsDirectory;
        foreach (string pattern in new[] { "*.partial", "*.tmp", "model-download.json", "imported.gguf", "model-download.gguf" })
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(modelsDir, pattern))
                {
                    try { freed += new FileInfo(file).Length; File.Delete(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        string errLog = Path.Combine(AppPaths.DataDirectory, "errors.log");
        if (File.Exists(errLog))
        {
            try { freed += new FileInfo(errLog).Length; File.Delete(errLog); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        AiStatus.Text = freed > 0 ? $"已清理临时缓存，释放 {FormatBytes(freed)}" : "当前没有需要清理的临时缓存";
    }

    async void Download_Click(object sender, RoutedEventArgs e)
    {
        busy = true;
        downloadCancellation = new CancellationTokenSource();
        CancelDownloadButton.IsEnabled = true;
        UpdateAi();
        try
        {
            var progress = new Progress<(long Received, long Total)>(p =>
                AiStatus.Text = $"正在下载：{FormatBytes(p.Received)} / {FormatBytes(p.Total)}");
            string completedPath = await new ResumableDownload().DownloadAsync(
                new Uri(DownloadUrl.Text.Trim()),
                DownloadHash.Text.Trim(),
                progress,
                downloadCancellation.Token);
            await TryAutoRegisterAndProbeAsync(completedPath);
        }
        catch (OperationCanceledException) { AiStatus.Text = "下载已暂停，稍后可继续下载"; }
        catch (Exception ex) { Diagnostics.Log("model-download", ex); AiStatus.Text = "下载或注册失败：" + ex.Message; }
        finally
        {
            downloadCancellation.Dispose();
            downloadCancellation = null;
            busy = false;
            CancelDownloadButton.IsEnabled = false;
            UpdateAi();
        }
    }

    void CancelDownload_Click(object sender, RoutedEventArgs e) => downloadCancellation?.Cancel();

    async void Setup_Click(object sender, RoutedEventArgs e)
    {
        isModalOpen = true;
        var dialog = new OpenFileDialog { Filter = "GGUF 模型 (*.gguf)|*.gguf", CheckFileExists = true, Multiselect = false };
        bool? picked;
        try { picked = dialog.ShowDialog(this); }
        finally { isModalOpen = false; }
        if (picked != true) return;

        busy = true;
        UpdateAi();
        string directory = AppPaths.ModelsDirectory;
        string destination = Path.Combine(directory, "imported.gguf");
        string tempDestination = destination + ".tmp";
        bool createdTemp = false;
        try
        {
            await using var input = new FileStream(dialog.FileName, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            byte[] magic = new byte[4];
            if (await input.ReadAsync(magic) != 4 || !magic.SequenceEqual("GGUF"u8.ToArray()))
                throw new InvalidDataException("所选文件不是有效的 GGUF 模型。");
            input.Position = 0;
            await using (var output = new FileStream(tempDestination, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true))
            {
                createdTemp = true;
                AiStatus.Text = "正在复制模型文件，请勿关闭窗口…";
                await input.CopyToAsync(output);
            }
            File.Move(tempDestination, destination, overwrite: true);
            createdTemp = false;
            await TryAutoRegisterAndProbeAsync(destination);
        }
        catch (Exception ex)
        {
            if (createdTemp) { try { File.Delete(tempDestination); } catch (IOException) { } }
            Diagnostics.Log("gguf-import", ex);
            AiStatus.Text = "导入失败：" + ex.Message;
        }
        finally { busy = false; UpdateAi(); }
    }

    async void AiEnabled_Changed(object sender, RoutedEventArgs e)
    {
        if (!aiInitialized) return;
        ready = false;
        try { settings.Save(AiEnabled.IsChecked == true); }
        catch (Exception ex) { Diagnostics.Log("settings-save", ex); AiStatus.Text = "设置保存失败"; }
        UpdateAi();
        if (AiEnabled.IsChecked == true) await ProbeAsync();
    }

    async void Probe_Click(object sender, RoutedEventArgs e) => await ProbeAsync();

    async Task ProbeAsync()
    {
        busy = true;
        ready = false;
        UpdateAi();
        AiStatus.Text = "正在连接本地 AI 服务…";
        try
        {
            try
            {
                if (await ai.HasModelAsync(OllamaClient.SystemUri))
                {
                    ready = true;
                    AiStatus.Text = "本地模型已就绪（共用本机 Ollama）";
                    return;
                }
            }
            catch (Exception) { }

            if (isolatedOllama.HasBundledRuntime && (isolatedOllama.IsRunning || isolatedOllama.HasRegisteredModelsOnDisk()))
            {
                AiStatus.Text = "正在启动内置隔离 AI 引擎…";
                if (await isolatedOllama.EnsureStartedAsync() && await ai.HasModelAsync(IsolatedOllamaManager.IsolatedUri))
                {
                    ready = true;
                    AiStatus.Text = "内置隔离 AI 已就绪（端口 11435）";
                    return;
                }
            }

            AiStatus.Text = isolatedOllama.HasBundledRuntime
                ? "尚未导入模型，请点右上角「模型管理」选择 GGUF 文件或下载"
                : "未检测到本机 Ollama 服务，启动后点「刷新连接」";
        }
        catch (Exception ex) { Diagnostics.Log("ai-probe", ex); AiStatus.Text = "AI 连接失败：" + ex.Message; }
        finally { busy = false; UpdateAi(); }
    }

    string BuildCompactSnapshot(Snapshot s)
    {
        double memUsedGb = s.MemoryUsed / 1073741824.0;
        double memTotalGb = s.MemoryTotal / 1073741824.0;
        double diskFreeGb = s.DiskFree / 1073741824.0;
        double diskTotalGb = s.DiskTotal / 1073741824.0;
        string gpuPart = s.Gpu is { Available: true } g
            ? $"GPU={g.Name} {g.Utilization:F0}% 显存{g.MemoryUsed / 1073741824.0:F1}/{g.MemoryTotal / 1073741824.0:F1}GB 温度{g.TemperatureC:F0}°C 功耗{g.PowerWatts:F0}W"
            : "GPU=不可用";
        string topProcs = string.Join("; ", s.Processes
            .OrderByDescending(p => p.Cpu)
            .Take(6)
            .Select(p => $"{p.Name}(CPU {p.Cpu:F1}%, 内存 {FormatBytes(p.Memory)})"));
        var recentEvents = store?.GetEventsSnapshot();
        string eventsPart = recentEvents is { Count: > 0 }
            ? string.Join("; ", recentEvents.TakeLast(5).Select(e => $"{e.Time:HH:mm} {e.Message}"))
            : "无";
        string ollamaPart = s.OllamaProcessCount > 0
            ? $"Ollama进程内存{FormatBytes(s.OllamaMemory)} CPU{s.OllamaCpu:F1}%"
            : "Ollama未运行";

        return $"时间={s.Time:HH:mm:ss} | CPU={s.Cpu:F1}% | 内存={s.MemoryPercent:F1}%({memUsedGb:F1}/{memTotalGb:F1}GB) | 系统盘剩={diskFreeGb:F1}/{diskTotalGb:F1}GB | 磁盘读写={s.DiskRead / 1048576.0:F1}/{s.DiskWrite / 1048576.0:F1}MB/s | 网速=下{s.Download / 1048576.0:F2}/上{s.Upload / 1048576.0:F2}MB/s | {gpuPart} | {ollamaPart} | Top进程=[{topProcs}] | 近期提醒=[{eventsPart}]";
    }

    async Task AskAsync(string question)
    {
        if (!ready || busy || latest == null) return;
        busy = true;
        warmedUp = true;
        askCancellation?.Cancel();
        askCancellation?.Dispose();
        askCancellation = new CancellationTokenSource();
        UpdateAi();
        Answer.Text = "正在连接模型…";
        try
        {
            Snapshot snapForAi = latest;
            if (currentGameMode == GameModeState.Normal)
            {
                try
                {
                    snapForAi = await Task.Run(() => collector.Capture(includeProcesses: true, includeDetailed: true, includeGpu: true, gameSafe: false));
                    latest = snapForAi;
                }
                catch (Exception) { }
            }
            string compact = BuildCompactSnapshot(snapForAi);
            Answer.Text = await ai.AskStreamAsync(
                compact,
                question,
                partial => Dispatcher.BeginInvoke(() => Answer.Text = partial),
                askCancellation.Token);
        }
        catch (OperationCanceledException) { Answer.Text = "已取消本次分析。"; }
        catch (Exception ex) { Diagnostics.Log("ai-ask", ex); Answer.Text = "分析失败：" + ex.Message; }
        finally { busy = false; UpdateAi(); }
    }

    async void Why_Click(object sender, RoutedEventArgs e) => await AskAsync("为什么可能卡顿？");
    async void Report_Click(object sender, RoutedEventArgs e) => await AskAsync("根据快照和近期异常生成健康报告。");

    async void Ask_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Question.Text))
        {
            string q = Question.Text.Trim();
            Question.Text = string.Empty;
            await AskAsync(q);
        }
    }

    void Question_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && AskButton.IsEnabled)
        {
            e.Handled = true;
            Ask_Click(sender, e);
        }
    }
}
