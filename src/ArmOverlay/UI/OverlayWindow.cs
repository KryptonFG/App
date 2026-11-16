using System.Runtime.InteropServices;
using ArmOverlay.Core;

namespace ArmOverlay.UI;

/// <summary>
/// The overlay surface: a borderless, topmost, click-through Win32 window sized exactly to the
/// selected monitor in PHYSICAL pixels (created via CreateWindowExW so WPF DPI virtualisation
/// cannot shrink it). The D3D11 swap chain is bound to its HWND by OverlayRenderer.
/// CRITICAL: SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) removes this window from every
/// capture API (Desktop Duplication / WGC / PrintScreen) → no feedback loop, and less compositor load.
/// </summary>
public sealed class OverlayWindow : IDisposable
{
    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;   // click-through
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;    // keep out of Alt-Tab
    private const int SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040, SWP_HIDEWINDOW = 0x0080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after,
        int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW([In] ref WNDCLASS lpWndClass);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int idx);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int idx, int val);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASS
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    private static readonly WndProcDelegate WndProc = WndProcImpl;
    private delegate IntPtr WndProcDelegate(IntPtr h, int msg, IntPtr w, IntPtr l);
    private static bool _classRegistered;
    private const string ClassName = "ArmOverlaySurface";
    private static readonly IntPtr HWND_TOPMOST = new(-1);

    public IntPtr Hwnd { get; private set; }
    public MonitorInfo Monitor { get; private set; } = null!;
    public bool IsClickThrough { get; private set; } = true;
    /// <summary>True when WDA_EXCLUDEFROMCAPTURE was accepted (Win10 2004+).</summary>
    public bool ExcludedFromCapture { get; private set; }

    /// <summary>Creates/positions the window on <paramref name="m"/> and applies capture exclusion.</summary>
    public void Show(MonitorInfo m)
    {
        Monitor = m;
        if (Hwnd == IntPtr.Zero)
        {
            if (!_classRegistered)
            {
                var wc = new WNDCLASS
                {
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(WndProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = ClassName,
                    hCursor = LoadCursorInternal(0x7F00 /*IDC_ARROW*/),
                };
                _classRegistered = RegisterClassW(ref wc) != 0;
            }
            Hwnd = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW,
                ClassName, "ARM-Overlay", WS_POPUP,
                m.X, m.Y, m.Width, m.Height, IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
            // Disallow DWM animations/transitions on this surface (lower latency jitter):
            int disableTransitions = 1;
            try { DwmSetWindowAttribute(Hwnd, 19 /*DWMSWA_*/, ref disableTransitions, 4); } catch { }
        }
        else
        {
            SetWindowPos(Hwnd, HWND_TOPMOST, m.X, m.Y, m.Width, m.Height, SWP_NOACTIVATE);
        }
        ShowWindow(Hwnd, 5 /*SW_SHOW*/);
        ApplyCaptureExclusion();
    }

    /// <summary>WDA_EXCLUDEFROMCAPTURE (0x11). If unavailable (older builds) falls back to WDA_MONITOR
    /// (visible only on the physical monitor, black to capture) and finally documents the limitation.</summary>
    private void ApplyCaptureExclusion()
    {
        if (Hwnd == IntPtr.Zero) return;
        ExcludedFromCapture = NativeMethods.SetWindowDisplayAffinity(Hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE);
        if (!ExcludedFromCapture)
            NativeMethods.SetWindowDisplayAffinity(Hwnd, NativeMethods.WDA_MONITOR); // legacy fallback
    }

    public void SetClickThrough(bool enabled)
    {
        if (Hwnd == IntPtr.Zero) return;
        int ex = GetWindowLong(Hwnd, -20 /*GWL_EXSTYLE*/);
        ex = enabled ? ex | WS_EX_TRANSPARENT | WS_EX_LAYERED : ex & ~(WS_EX_TRANSPARENT);
        SetWindowLong(Hwnd, -20, ex);
        IsClickThrough = enabled;
    }

    public void Hide()
    {
        if (Hwnd != IntPtr.Zero) SetWindowPos(Hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_HIDEWINDOW | SWP_NOACTIVATE);
    }

    public void Dispose()
    {
        if (Hwnd != IntPtr.Zero) { DestroyWindow(Hwnd); Hwnd = IntPtr.Zero; }
    }

    private static IntPtr WndProcImpl(IntPtr h, int msg, IntPtr w, IntPtr l) => DefWindowProcW(h, msg, w, l);

    [DllImport("user32.dll")] private static extern IntPtr LoadCursorW(IntPtr h, int id);
    private static IntPtr LoadCursorInternal(int id) => LoadCursorW(IntPtr.Zero, id);
}
