using System.Windows;
using ArmOverlay.UI;

namespace ArmOverlay;

/// <summary>
/// Application entry point. Boots the view-model (composition root), shows the control panel,
/// installs the tray icon on a message pump thread and enforces single-instance semantics so a
/// second launch just focuses the existing panel instead of stacking overlays.
/// </summary>
public partial class App : Application
{
    private AppViewModel? _vm;
    private MainWindow? _panel;
    private TrayMessageWindow? _trayWnd;
    private static readonly Mutex SingleInstance = new(true, @"Local\ARM-Overlay.SingleInstance");

    protected override void OnStartup(StartupEventArgs e)
    {
        if (!SingleInstance.WaitOne(TimeSpan.FromSeconds(2)))
        {
            // Another instance owns the overlay — bring its panel forward and exit.
            MessageBox.Show("ARM-Overlay is already running (check the system tray).",
                            "ARM-Overlay", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;   // closing the panel must NOT kill the overlay/tray

        _vm = new AppViewModel();
        _vm.TogglePanelRequested += TogglePanel;

        // Hidden message-only window hosts the tray icon callback (Shell_NotifyIcon needs an HWND
        // with a running message loop; WPF's dispatcher provides it).
        _trayWnd = new TrayMessageWindow();
        _vm.Tray = new Security.TrayIcon(_trayWnd.Hwnd);
        _trayWnd.ActivateRequested += TogglePanel;
        _trayWnd.ExitRequested += () => { SaveAndExit(); };

        _panel = new MainWindow { DataContext = _vm };
        _panel.Closing += (_, args) =>
        {
            // Minimize to tray instead of exiting (spec: panel must not get in the way).
            args.Cancel = true;
            _panel!.Hide();
            _vm!.Tray?.ShowBalloon("ARM-Overlay still running",
                "Panel hidden to tray. Ctrl+Alt+F9 shows it again; hotkeys keep working.");
        };
        _panel.Show();

        _vm.Tray.ShowBalloon("ARM-Overlay started",
            "Hotkeys: Ctrl+Alt+O toggle overlay · Ctrl+Alt+F9 panel · Ctrl+Alt+End EMERGENCY STOP.");
    }

    private void TogglePanel()
    {
        if (_panel == null) return;
        if (_panel.IsVisible) { _panel.Hide(); }
        else { _panel.Show(); _panel.WindowState = WindowState.Normal; _panel.Activate(); }
    }

    private void SaveAndExit()
    {
        try { _vm?.SaveProfile(); } catch { }
        _vm?.Dispose();
        _trayWnd?.Dispose();
        SingleInstance.ReleaseMutex();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _vm?.Dispose();
        base.OnExit(e);
    }
}
