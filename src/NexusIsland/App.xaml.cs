using System.IO;
using System.Threading;
using System.Windows;
using System.Drawing;
using System.Windows.Forms;
using Nexus.Core;
using Application = System.Windows.Application;
using NexusIsland.Platform;

namespace NexusIsland;

/// <summary>
/// Application entry: single-instance guard, crash logging, tray icon.
/// The island never requires elevation (asInvoker in app.manifest).
/// </summary>
public partial class App : Application
{
    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            FileLogger.Write($"UNHANDLED: {args.ExceptionObject}");
        DispatcherUnhandledException += (_, args) =>
        {
            FileLogger.Write($"UNHANDLED (dispatcher): {args.Exception}");
            args.Handled = true; // island must survive a module/UI fault
        };

        _singleInstance = new Mutex(initiallyOwned: true, "NexusIsland.SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            // Second launch: signal the running island to show itself instead
            // of exiting silently (a silent exit reads as "launched into the
            // tray only" when the island happens to be hidden).
            try
            {
                using var handle = EventWaitHandle.OpenExisting("NexusIsland.ShowSignal");
                handle.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { /* owner is starting up; nothing to signal yet */ }

            Shutdown();
            return;
        }

        // Primary instance: listen for second launches on a named auto-reset
        // event; each pulse asks the window to show/expand (never collapse).
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "NexusIsland.ShowSignal");
        var signalThread = new Thread(() =>
        {
            try
            {
                while (_showSignal.WaitOne())
                {
                    _window?.Dispatcher.InvokeAsync(() => _window?.ShowFromSecondLaunch());
                }
            }
            catch (ObjectDisposedException) { /* shutting down */ }
        })
        { IsBackground = true, Name = "ShowSignal" };
        signalThread.Start();

        // UPD-1 crash-loop guard: if the previous first run of a new version died
        // before the window loaded, files were restored from backup — exit now so
        // the next launch runs the known-good build instead of crashing again.
        if (new UpdateService().StartupGuard() is UpdateStartupGuardResult.RestoredAfterCrash or UpdateStartupGuardResult.RestoreFailed)
        {
            Shutdown();
            return;
        }

        try
        {
            _window = new MainWindow();
        }
        catch (Exception ex)
        {
            // A window that failed to construct must not leave a headless zombie process.
            FileLogger.Write($"UNHANDLED (startup): {ex}");
            Shutdown();
            return;
        }

        MainWindow = _window;
        _window.Show();

        SetupTrayIcon();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _showSignal?.Dispose();
        _trayIcon?.Dispose();
        _window?.ShutdownCleanly();
        try { _singleInstance?.ReleaseMutex(); }
        catch (ApplicationException) { /* owned by another thread (second-instance exit path) */ }
        base.OnExit(e);
    }

    private void SetupTrayIcon()
    {
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Показать остров", null, (_, _) => _window?.ToggleExpanded());
        menu.Items.Add("Свернуть в капсулу", null, (_, _) => _window?.SetState(IslandState.Idle));
        menu.Items.Add("Скрыть", null, (_, _) => _window?.SetState(IslandState.Hidden));
        menu.Items.Add("-");
        var dndItem = new System.Windows.Forms.ToolStripMenuItem("Не беспокоить") { CheckOnClick = true };
        dndItem.Click += (_, _) => _window?.SetDoNotDisturb(dndItem.Checked);
        menu.Items.Add(dndItem);
        var focusItem = new System.Windows.Forms.ToolStripMenuItem("Режим фокуса") { CheckOnClick = true };
        focusItem.Click += (_, _) => _window?.SetFocusMode(focusItem.Checked);
        menu.Items.Add(focusItem);
        menu.Items.Add("-");
        menu.Items.Add("Выход", null, (_, _) => Shutdown());

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = TrayTooltipText.Format(AppVersionInfo.Current),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _trayIcon.DoubleClick += (_, _) => _window?.ToggleExpanded();
        _window!.TrayMenuStateChanged += (dnd, focus) =>
        {
            dndItem.Checked = dnd;
            focusItem.Checked = focus;
        };
    }
}
