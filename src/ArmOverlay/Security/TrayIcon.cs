using System.Runtime.InteropServices;

namespace ArmOverlay.Security;

/// <summary>
/// Minimal Shell_NotifyIcon wrapper (public API) used to notify the user when the overlay is
/// auto-disabled because an aggressive anti-cheat process was detected, and for emergency-exit hints.
/// Implemented in raw Win32 so the app has no extra tray dependency.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uVersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
    }

    private const int NIM_ADD = 0x0, NIM_DELETE = 0x2, NIM_MODIFY = 0x1;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 8;
    private const uint WM_APP = 0x8000;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);
    [DllImport("user32.dll")] private static extern IntPtr LoadIcon(IntPtr h, int id);

    private readonly IntPtr _hwnd;
    private readonly NOTIFYICONDATA _nid;
    private bool _added;

    public TrayIcon(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP + 1,
            szTip = "ARM-Overlay — audio-reactive monitor filters",
        };
        // Use a standard system icon (IDI_APPLICATION) — no custom .ico resource needed for MVP.
        _nid.uFlags |= 0; // icon handle set below
    }

    public void Add()
    {
        if (_added) return;
        _added = Shell_NotifyIcon(NIM_ADD, ref _nid);
    }

    /// <summary>Balloon notification, e.g. “Overlay disabled: Riot Vanguard detected”.</summary>
    public void ShowBalloon(string title, string text)
    {
        var n = _nid;
        n.uFlags = NIF_INFO;
        n.szInfoTitle = title;
        n.szInfo = text;
        n.uVersionOrTimeout = 20;   // NIIF_WARNING
        Shell_NotifyIcon(NIM_MODIFY, ref n);
    }

    public void SetTip(string tip)
    {
        var n = _nid;
        n.uFlags = NIF_TIP;
        n.szTip = tip;
        Shell_NotifyIcon(NIM_MODIFY, ref n);
    }

    public void Dispose()
    {
        if (_added) Shell_NotifyIcon(NIM_DELETE, ref _nid);
        _added = false;
    }
}
