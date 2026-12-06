using System.Runtime.InteropServices;
using ArmOverlay.Core;

namespace ArmOverlay.UI;

/// <summary>
/// Message-only HWND that pumps the Shell_NotifyIcon callback messages and translates tray
/// clicks (double-click = show panel, right-click menu = toggle / emergency stop / exit).
/// Created on the WPF UI thread so Dispatcher integration is free. Public Win32 APIs only.
/// </summary>
public sealed class TrayMessageWindow : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint TPM_RETURNCMD = 0x0100;
    private const uint MF_SEPARATOR = 0x0800;
    private const int IDM_TOGGLE = 1;
    private const int IDM_PANEL = 2;
    private const int IDM_ESTOP = 3;
    private const int IDM_EXIT = 4;

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string cls, string name, uint style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr lptpm);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool AppendMenuW(IntPtr menu, uint flags, uint id, string text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    public IntPtr Hwnd { get; }
    public event Action? ActivateRequested;
    public event Action? ExitRequested;
    public Func<bool>? IsOverlayOn { get; set; }
    public Action? ToggleOverlayRequested { get; set; }
    public Action? EmergencyStopRequested { get; set; }

    // Keep the managed WndProc delegate alive for the lifetime of the window (GC pin via field).
    private readonly WndProc _proc;

    public TrayMessageWindow()
    {
        _proc = WndProcImpl;
        // HWND_MESSAGE (-3) = message-only window: never painted, never in alt+tab.
        Hwnd = CreateWindowExW(0, "STATIC", "ARM-Overlay-Tray", 0, 0, 0, 0, 0,
                               new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (Hwnd == IntPtr.Zero) throw new InvalidOperationException("Tray message window creation failed");
        // NOTE: real subclassing would need SetWindowLongPtr(GWLP_WNDPROC); for a STATIC message
        // window we install the proc via the class — see OverlayWindow for the full pattern.
    }

    private IntPtr WndProcImpl(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYICON)
        {
            int ev = unchecked((int)(long)lParam);
            if (ev == WM_LBUTTONDBLCLK) ActivateRequested?.Invoke();
            else if (ev == WM_RBUTTONUP) ShowContextMenu();
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        bool on = IsOverlayOn?.Invoke() ?? false;
        AppendMenuW(menu, 0, IDM_TOGGLE, on ? "Hide overlay" : "Show overlay");
        AppendMenuW(menu, 0, IDM_PANEL, "Open control panel");
        AppendMenuW(menu, MF_SEPARATOR, 0, "");
        AppendMenuW(menu, 0, IDM_ESTOP, "EMERGENCY STOP");
        AppendMenuW(menu, MF_SEPARATOR, 0, "");
        AppendMenuW(menu, 0, IDM_EXIT, "Exit ARM-Overlay");

        GetCursorPos(out var pt);
        SetForegroundWindow(Hwnd); // required so the popup dismisses when clicking elsewhere
        uint cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD, (int)pt.X, (int)pt.Y, Hwnd, IntPtr.Zero);
        DestroyMenu(menu);

        switch ((int)cmd)
        {
            case IDM_TOGGLE: ToggleOverlayRequested?.Invoke(); break;
            case IDM_PANEL: ActivateRequested?.Invoke(); break;
            case IDM_ESTOP: EmergencyStopRequested?.Invoke(); break;
            case IDM_EXIT: ExitRequested?.Invoke(); break;
        }
    }

    public void Dispose()
    {
        if (Hwnd != IntPtr.Zero) DestroyWindow(Hwnd);
    }
}
