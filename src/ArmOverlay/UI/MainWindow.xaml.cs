using System.Windows;
using System.Windows.Interop;
using ArmOverlay.Core;

namespace ArmOverlay.UI;

/// <summary>
/// Control panel window. Two safety-critical behaviours in code-behind:
/// 1) WDA_EXCLUDEFROMCAPTURE on the panel HWND — the settings UI itself must never appear in
///    the captured monitor image (otherwise dragging a slider would flicker inside the overlay).
/// 2) Non-topmost, normal window — it must not float over games accidentally.
/// </summary>
public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Topmost = false;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_EXCLUDEFROMCAPTURE))
        {
            // Older builds: legacy WDA_MONITOR keeps us out of most capture paths.
            NativeMethods.SetWindowDisplayAffinity(hwnd, NativeMethods.WDA_MONITOR);
        }
    }
}
