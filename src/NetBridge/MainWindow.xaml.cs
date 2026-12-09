using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using NetBridge.Services;
using NetBridge.ViewModels;

namespace NetBridge;

public partial class MainWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly MainViewModel _vm = new();
    private readonly TrayService _tray = new();
    private bool _allowClose;
    private bool _hintShown;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;

        _tray.ShowLabel = () => _vm.L["TrayShow"];
        _tray.ExitLabel = () => _vm.L["TrayExit"];
        _tray.ToggleText = active => active ? _vm.L["Stop"] : _vm.L["Start"];
        _tray.ShowRequested += () => Dispatcher.Invoke(ShowFromTray);
        _tray.ToggleRequested += () => Dispatcher.Invoke(() => _vm.ToggleShareCommand.Execute(null));
        _tray.ExitRequested += () => Dispatcher.Invoke(ExitApplication);

        _vm.SharingChanged += (active, tip) => Dispatcher.Invoke(() => { _tray.SetActive(active); _tray.SetTooltip(tip); });
        _vm.Notice += (title, msg) => Dispatcher.Invoke(() => _tray.Notify(title, msg));

        Loaded += async (_, _) => await _vm.InitializeAsync();
        StateChanged += (_, _) => { if (WindowState == WindowState.Minimized && _vm.MinimizeToTray) Hide(); };
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose && _vm.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_hintShown) { _hintShown = true; _tray.Notify("NetBridge", _vm.L["TrayHint"]); }
            return;
        }
        base.OnClosing(e);
    }

    private async void ExitApplication()
    {
        _allowClose = true;
        try { await _vm.ShutdownAsync(); } catch (Exception ex) { Log.Info("exit: " + ex.Message); }
        _tray.Dispose();
        Application.Current.Shutdown();
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
        e.Handled = true;
    }
}
