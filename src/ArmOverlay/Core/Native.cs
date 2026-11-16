using System.Runtime.InteropServices;

namespace ArmOverlay.Core;

/// <summary>Monitor metadata gathered from EnumDisplaySettingsW + GetDpiForMonitor (public Win32 only).</summary>
public sealed record MonitorInfo(
    string DevicePath,          // \\.\DISPLAY1
    string FriendlyName,        // from DISPLAYCONFIG / WMI-friendly label
    int X, int Y,               // virtual-screen origin (physical pixels)
    int Width, int Height,      // physical resolution
    int DpiX, int DpiY,
    bool IsPrimary,
    int Hz)
{
    public string Label => $"{FriendlyName} · {Width}×{Height} @ {Hz} Hz · DPI {DpiX}" + (IsPrimary ? " · Primary" : "");
    public override string ToString() => Label;
}

internal static class NativeMethods
{
    public const int ENUM_CURRENT_SETTINGS = -1;
    public const int CDS_TEST = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion, dmDriverVersion;
        public short dmSize, dmDriverExtra;
        public int dmFields;
        public int dmPositionX, dmPositionY;
        public int dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel, dmPelsWidth, dmPelsHeight;
        public int dmDisplayFlags, dmDisplayFrequency, dmICMMethod, dmICMIntent;
        public int dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    public const int MDT_EFFECTIVE_DPI = 0;

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromPoint(int ptX, int ptY, uint flags); // 2 = MONITOR_DEFAULTTONEAREST

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr CreateEventEx(IntPtr sa, IntPtr name, int flags, int access);

    [DllImport("user32.dll")]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_MONITOR = 0x00000001;         // show only on monitor / capture-allowed sinks
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011; // Windows 10 2004+: invisible to all capture APIs

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex); // 79 = SM_CMETRICS... used for virtual screen metrics elsewhere
}

/// <summary>Enumerates active monitors with resolution, refresh rate and per-monitor DPI.</summary>
public static class DisplayEnumerator
{
    public static List<MonitorInfo> EnumerateMonitors()
    {
        var list = new List<MonitorInfo>();
        var dd = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
        for (uint i = 0; NativeMethods.EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            const int DISPLAY_DEVICE_ACTIVE = 0x1, DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) == 0) continue;

            var dev = new NativeMethods.DISPLAY_DEVICE { cb = Marshal.SizeOf<NativeMethods.DISPLAY_DEVICE>() };
            if (!NativeMethods.EnumDisplayDevices(dd.DeviceName, 0, ref dev, 0)) continue;

            var mode = new NativeMethods.DEVMODE();
            if (NativeMethods.EnumDisplaySettings(dd.DeviceName, NativeMethods.ENUM_CURRENT_SETTINGS, ref mode) != 0)
            {
                IntPtr hmon = NativeMethods.MonitorFromPoint(mode.dmPositionX + 1, mode.dmPositionY + 1, 2);
                uint dx = 96, dy = 96;
                if (hmon != IntPtr.Zero) NativeMethods.GetDpiForMonitor(hmon, NativeMethods.MDT_EFFECTIVE_DPI, out dx, out dy);

                list.Add(new MonitorInfo(
                    dd.DeviceName, FriendlyName(dev.DeviceString),
                    mode.dmPositionX, mode.dmPositionY,
                    mode.dmPelsWidth, mode.dmPelsHeight,
                    (int)dx, (int)dy,
                    (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0,
                    Math.Max(1, mode.dmDisplayFrequency)));
            }
        }
        return list;
    }

    private static string FriendlyName(string deviceString)
    {
        // "Generic PnP Monitor on NVIDIA GeForce RTX 3060" → keep first segment before " on "
        int idx = deviceString.IndexOf(" on ", StringComparison.OrdinalIgnoreCase);
        return idx > 0 ? deviceString[..idx] : deviceString;
    }
}
