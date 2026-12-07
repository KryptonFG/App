using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace ArmOverlay.Core;

/// <summary>
/// Global hotkeys via RegisterHotKey (public Win32). Runs its own message loop on a dedicated
/// background thread and marshals callbacks to the UI dispatcher of the subscriber.
/// Hotkeys: overlay toggle, EMERGENCY hide (kill switch), control-panel show/hide.
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll")] private static extern IntPtr CreateWindowExW(int ex, string cls, string title, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint minF, uint maxF);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr h, int msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassW(ref WNDCLASS wc);
    [DllImport("kernel32.dll")] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern bool PostQuitMessage(int code);

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_NOREPEAT = 0x4000;
    private const int WS_EX_TOOLWINDOW = 0x80;   // hidden message-only window
    private const int HWND_MESSAGE = -3;

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int ptX, ptY; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style; public IntPtr lpfnWndProc; public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
    }

    public enum Action { ToggleOverlay, EmergencyHide, TogglePanel }

    private readonly Dictionary<int, Action> _ids = new();
    private readonly Thread _thread;
    private IntPtr _hwnd;
    private volatile bool _running;
    private int _nextId = 100;

    /// <summary>Invoked on the hotkey thread — callers must marshal to the UI themselves.</summary>
    public event Action<Action>? HotkeyPressed;

    // Cross-thread work queue: registration/unregistration executes on the loop thread that owns
    // the HWND (RegisterHotKey posts WM_HOTKEY to *that* window's message queue).
    private static readonly object s_gate = new();
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly ManualResetEventSlim _started = new(false);
    private const uint WM_ARM_NULL = 0x0400 | 0x2000;   // wake-up message (WM_NULL is filtered by GetMessage)

    public HotkeyManager()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "ARM-Hotkeys", Priority = ThreadPriority.Normal };
        _running = true;
        _thread.Start();
    }

    /// <summary>Parses strings like "Ctrl+Alt+O", "Ctrl+Alt+End", "Ctrl+Shift+F9".
    /// Returns false on parse error or if the combination is already taken by another application.</summary>
    public bool TryRegister(Action action, string spec)
    {
        if (!TryParse(spec, out uint mods, out uint vk)) return false;
        int id = Interlocked.Increment(ref _nextId);
        var done = new ManualResetEventSlim(false);
        bool ok = false;
        _started.Wait(2000);                            // wait for the loop thread to create its HWND
        _queue.Enqueue(() =>
        {
            ok = RegisterHotKey(_hwnd, id, mods | MOD_NOREPEAT, vk);
            if (ok) _ids[id] = action;
            done.Set();
        });
        PostThreadMessage(_loopTid, WM_ARM_NULL, IntPtr.Zero, IntPtr.Zero); // wake GetMessageW to drain the queue
        done.Wait(1000);
        return ok;
    }

    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    private uint _loopTid;

    private void Loop()
    {
        _loopTid = GetCurrentThreadId();
        var wc = new WNDCLASS
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(new WndProc(WndProcImpl)),
            hInstance = GetModuleHandle(null),
            lpszClassName = "ArmOverlayHotkeyWnd",
        };
        RegisterClassW(ref wc);
        _hwnd = CreateWindowExW(0, "ArmOverlayHotkeyWnd", "", 0, 0, 0, 0, 0,
                                new IntPtr(HWND_MESSAGE), IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);
        _started.Set();

        while (_running && GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            while (_queue.TryDequeue(out var w)) w();
            if (msg.message == WM_HOTKEY && _ids.TryGetValue(msg.wParam.ToInt32(), out var act))
                HotkeyPressed?.Invoke(act);
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private delegate IntPtr WndProc(IntPtr h, int msg, IntPtr w, IntPtr l);
    private static IntPtr WndProcImpl(IntPtr h, int m, IntPtr w, IntPtr l) => DefWindowProcW(h, m, w, l);

    private static bool TryParse(string spec, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        foreach (var raw in spec.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string part = raw.ToLowerInvariant();
            switch (part)
            {
                case "ctrl": mods |= MOD_CONTROL; continue;
                case "alt": mods |= MOD_ALT; continue;
                case "shift": mods |= MOD_SHIFT; continue;
            }
            vk = KeyToVk(part);
            if (vk == 0) return false;
        }
        return vk != 0;
    }

    private static uint KeyToVk(string key)
    {
        if (key is "end") return 0x23;
        if (key is "home") return 0x24;
        if (key.Length > 1 && key[0] == 'f' && int.TryParse(key[1..], out int fn) && fn is >= 1 and <= 24)
            return (uint)(0x70 + fn - 1);
        if (key.Length == 1)
        {
            char c = char.ToUpperInvariant(key[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') return c;
        }
        return 0;
    }

    public void UnregisterAll()
    {
        _queue.Enqueue(() =>
        {
            foreach (var id in _ids.Keys.ToList()) UnregisterHotKey(_hwnd, id);
            _ids.Clear();
        });
        PostThreadMessage(_loopTid, WM_ARM_NULL, IntPtr.Zero, IntPtr.Zero);
    }

    public void Dispose()
    {
        _running = false;
        // PostQuitMessage must run on the loop thread — marshal it like every other operation.
        _queue.Enqueue(() => PostQuitMessage(0));
        PostThreadMessage(_loopTid, WM_ARM_NULL, IntPtr.Zero, IntPtr.Zero);
        try { _thread.Join(500); } catch { }
    }
}
