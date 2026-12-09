using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using NetBridge.Services;
using Wpf.Ui.Appearance;

namespace NetBridge;

public partial class App : Application
{
    private static Mutex? _single;
    private EventWaitHandle? _showEvent;
    private MainWindow? _window;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        // ---- watchdog mode: headless copy that cleans up if the main process dies ----
        if (e.Args.Length >= 2 && e.Args[0] == "--watchdog" && int.TryParse(e.Args[1], out var watchedPid))
        {
            _ = Task.Run(() =>
            {
                try { using var p = Process.GetProcessById(watchedPid); p.WaitForExit(); } catch { }
                Thread.Sleep(1000);
                SafeCleanup.RunFromState(false, watchedPid);
                Dispatcher.Invoke(Shutdown);
            });
            return;
        }

        // ---- single instance ----
        _single = new Mutex(true, @"Global\NetBridge_imonz_SingleInstance", out bool created);
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Global\NetBridge_imonz_Show");
        if (!created)
        {
            _showEvent.Set();
            Shutdown();
            return;
        }
        var waiter = new Thread(() =>
        {
            while (_showEvent.WaitOne())
                Dispatcher.BeginInvoke(() => _window?.ShowFromTray());
        }) { IsBackground = true };
        waiter.Start();

        // ---- crash-proof cleanup hooks ----
        int me = Environment.ProcessId;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeCleanup.RunFromState(false, me);
        AppDomain.CurrentDomain.UnhandledException += (_, ev) => { Log.Info("Unhandled: " + ev.ExceptionObject); SafeCleanup.RunFromState(false, me); };
        Console.CancelKeyPress += (_, _) => SafeCleanup.RunFromState(false, me);
        SystemEvents.SessionEnding += (_, _) => SafeCleanup.RunFromState(false, me);
        SessionEnding += (_, _) => SafeCleanup.RunFromState(false, me);
        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Info("UI exception: " + ev.Exception);
            ev.Handled = true;
            MessageBox.Show(ev.Exception.Message, "NetBridge", MessageBoxButton.OK, MessageBoxImage.Warning);
        };

        // ---- startup recovery: revert anything a previous crash/kill/reboot left behind ----
        SafeCleanup.RunFromState(startupRecovery: true);

        try { ApplicationAccentColorManager.Apply(Color.FromRgb(0x00, 0xE6, 0x76), ApplicationTheme.Dark); } catch { }

        bool minimized = Array.Exists(e.Args, a => a == "--minimized");
        _window = new MainWindow();
        MainWindow = _window;
        if (minimized) _window.WindowState = WindowState.Minimized;
        _window.Show();
    }
}

