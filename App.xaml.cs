using System.Windows;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using AeroMonitor.UI;
namespace AeroMonitor;
public partial class App : Application
{
    const string LockName = @"Local\AeroMonitor.SingleInstance.v1";
    const string EventName = @"Local\AeroMonitor.Activate.v1";
    Mutex? instanceLock;
    EventWaitHandle? activationEvent;
    RegisteredWaitHandle? activationWait;

    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            Storage.Diagnostics.Log("ui-unhandled", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                Storage.Diagnostics.Log("domain-unhandled", ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Storage.Diagnostics.Log("task-unobserved", args.Exception);
            args.SetObserved();
        };
        SessionEnding += (_, _) =>
        {
            try { MainWindow?.Close(); } catch { }
        };
        bool first;
        try
        {
            instanceLock = new Mutex(true, LockName, out first);
        }
        catch (AbandonedMutexException)
        {
            first = true;
        }
        catch (Exception ex)
        {
            Storage.Diagnostics.Log("mutex-init", ex);
            first = true;
        }
        if (!first)
        {
            try { using var signal = EventWaitHandle.OpenExisting(EventName); signal.Set(); }
            catch (WaitHandleCannotBeOpenedException) { ActivateExisting(); }
            catch { }
            try { instanceLock?.Dispose(); } catch { }
            instanceLock = null;
            Shutdown(); return;
        }
        // Older builds do not own the mutex. Do not create another monitor beside one.
        if (FindExisting())
        {
            try { instanceLock?.ReleaseMutex(); } catch { }
            try { instanceLock?.Dispose(); } catch { }
            instanceLock = null;
            Shutdown(); return;
        }
        try
        {
            activationEvent = new EventWaitHandle(false, EventResetMode.AutoReset, EventName);
            activationWait = ThreadPool.RegisterWaitForSingleObject(activationEvent, (_, _) => Dispatcher.BeginInvoke(new Action(ActivateWindow)), null, Timeout.Infinite, false);
        }
        catch (Exception ex)
        {
            Storage.Diagnostics.Log("activation-event", ex);
        }
        MainWindow = new MainWindow();
        Collection.ProcessPerformanceHelper.ApplyBackgroundEfficiency(gameMode: false);
        MainWindow.Show();
    }
    static bool FindExisting()
    {
        bool found = false;
        using var current = Process.GetCurrentProcess();
        foreach (var process in Process.GetProcessesByName("AeroMonitor"))
            using (process) try { if (process.Id == current.Id || process.SessionId != current.SessionId || process.StartTime >= current.StartTime) continue; found = true; var handle = process.MainWindowHandle; if (handle != IntPtr.Zero) { ShowWindowAsync(handle, 9); SetForegroundWindow(handle); } } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { found = true; }
        return found;
    }
    static void ActivateExisting() => FindExisting();
    void ActivateWindow() { if (MainWindow == null) return; if (MainWindow.WindowState == WindowState.Minimized) MainWindow.WindowState = WindowState.Normal; MainWindow.Show(); MainWindow.Activate(); if (MainWindow is MainWindow mw) mw.ExpandBoard(); MainWindow.Focus(); }
    protected override void OnExit(ExitEventArgs e) { activationWait?.Unregister(null); activationEvent?.Dispose(); if (instanceLock != null) { instanceLock.ReleaseMutex(); instanceLock.Dispose(); } base.OnExit(e); }
}