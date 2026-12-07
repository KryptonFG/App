using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using ArmOverlay.Audio;
using ArmOverlay.Core;
using ArmOverlay.Filters;
using ArmOverlay.Rendering;
using ArmOverlay.Security;

namespace ArmOverlay.UI;

/// <summary>
/// Composition root / view-model of the control panel. Owns every service, wires the anti-cheat
/// kill-switch logic and exposes bindable state for the WPF UI (tabs: Filters / Audio / Overlay /
/// Security / Profiles). All UI-affecting events from background threads are marshalled via
/// Application.Current.Dispatcher — the render loop never touches the UI thread directly.
/// </summary>
public sealed class AppViewModel : INotifyPropertyChanged, IDisposable
{
    // ---------- services ----------
    public AudioAnalyzer Analyzer { get; } = new();
    public AudioCaptureService Audio { get; }
    public FilterEngine Engine { get; }
    public AnticheatConfig AnticheatConfig { get; private set; }
    public AnticheatWatcher? Watcher { get; private set; }
    public HotkeyManager Hotkeys { get; } = new();
    public List<MonitorInfo> Monitors { get; private set; } = DisplayEnumerator.EnumerateMonitors();
    public AppSettings Settings { get; } = AppSettings.Load();
    public TrayIcon? Tray { get; set; }

    // ---------- overlay runtime ----------
    private OverlayWindow? _overlayWin;
    private OverlayRenderer? _renderer;
    private MonitorInfo? _selectedMonitor;
    private bool _overlayVisible;
    private bool _emergencyHidden;   // stays true until user explicitly re-enables

    // ---------- filter cards ----------
    public List<FilterSettings> Filters { get; } =
        Enum.GetValues<FilterKind>().Select(k => new FilterSettings(k)).ToList();

    // ---------- bindable state ----------
    private OverlayStats _stats;
    public OverlayStats Stats { get => _stats; private set { _stats = value; OnChanged(); } }

    private string _audioSourceDescription = "Not started";
    public string AudioSourceDescription { get => _audioSourceDescription; private set { _audioSourceDescription = value; OnChanged(); } }

    public bool OverlayEnabled => _overlayVisible;

    public bool EmergencyBlocked => _emergencyHidden;

    private string _securityStatus = "Protection armed — no risky processes detected.";
    public string SecurityStatus { get => _securityStatus; private set { _securityStatus = value; OnChanged(); } }

    public int TargetFps
    {
        get => Settings.GetOrCreateActive().TargetFps;
        set { var v = Math.Clamp(value, 30, 144); Settings.GetOrCreateActive().TargetFps = v; _renderer?.SetTargetFps(v); OnChanged(); Save(); } }

    public double GlobalIntensity
    {
        get => Engine.GlobalIntensity;
        set { Engine.GlobalIntensity = value; OnChanged(); Save(); }
    }

    public bool ClickThrough
    {
        get => _overlayWin?.IsClickThrough ?? true;
        set { _overlayWin?.SetClickThrough(value); OnChanged(); Save(); }
    }

    /// <summary>Latest spectrum snapshot for the UI visualiser (may be null before audio starts).</summary>
    public SpectrumSnapshot? CurrentSpectrum => Analyzer.Latest;

    /// <summary>True when per-app loopback is available on this OS build.</summary>
    public static bool SupportsProcessLoopback => Audio.ProcessLoopbackCapture.IsSupported;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public AppViewModel()
    {
        Audio = new AudioCaptureService(Analyzer);
        Engine = new FilterEngine(Analyzer);
        AnticheatConfig = AnticheatConfig.Load(AppSettings.AnticheatListPath);

        // Restore the monitor saved in the active profile (by device path) before building the overlay.
        var savedPath = Settings.GetOrCreateActive().MonitorDevicePath;
        _selectedMonitor = Monitors.FirstOrDefault(m => m.DevicePath == savedPath)
                        ?? Monitors.FirstOrDefault(m => m.IsPrimary) ?? Monitors.FirstOrDefault();

        Audio.Error += msg => Ui(() => AudioSourceDescription = "⚠ " + msg);

        Hotkeys.HotkeyPressed += act => Ui(() =>
        {
            switch (act)
            {
                case HotkeyManager.Action.ToggleOverlay: OverlayEnabled = !OverlayEnabled; break;
                case HotkeyManager.Action.EmergencyHide: EmergencyKillSwitch(); break;
                case HotkeyManager.Action.TogglePanel: TogglePanelRequested?.Invoke(); break;
            }
        });

        StartWatcher();
        LoadProfileIntoFilters();
        RegisterDefaultHotkeys();
        RebuildOverlay();                                       // create the (hidden) surface + renderer up front
    }

    /// <summary>Re-enumerate monitors after a hotplug / resolution change (Settings → Refresh).</summary>
    public void RefreshMonitors()
    {
        var oldPath = _selectedMonitor?.DevicePath;
        Monitors = DisplayEnumerator.EnumerateMonitors();
        _selectedMonitor = Monitors.FirstOrDefault(m => m.DevicePath == oldPath)
                        ?? Monitors.FirstOrDefault(m => m.IsPrimary) ?? Monitors.FirstOrDefault();
        OnChanged(nameof(Monitors));
        OnChanged(nameof(SelectedMonitor));
        RebuildOverlay();
    }

    private void RegisterDefaultHotkeys()
    {
        Hotkeys.TryRegister(HotkeyManager.Action.ToggleOverlay, Settings.HotkeyToggleOverlay);
        Hotkeys.TryRegister(HotkeyManager.Action.EmergencyHide, Settings.HotkeyEmergencyHide);
        Hotkeys.TryRegister(HotkeyManager.Action.TogglePanel, Settings.HotkeyTogglePanel);
    }

    public event Action? TogglePanelRequested;

    // ================= overlay lifecycle =================

    public MonitorInfo? SelectedMonitor
    {
        get => _selectedMonitor;
        set { _selectedMonitor = value; OnChanged(); RebuildOverlay(); }
    }

    /// <summary>Creates/recreates borderless topmost overlay window + renderer on the selected monitor.</summary>
    private void RebuildOverlay()
    {
        var wasVisible = _overlayVisible;
        TeardownOverlay();
        if (_selectedMonitor == null) return;

        _overlayWin = new OverlayWindow();
        _overlayWin.Show(_selectedMonitor);                       // creates HWND sized to physical pixels
        _renderer = new OverlayRenderer(Engine, Analyzer);
        if (!_renderer.Initialize(_overlayWin.Hwnd, _selectedMonitor))
        {
            SecurityStatus = "Direct3D device creation failed — check GPU drivers.";
            return;
        }
        _renderer.SetFiltersProvider(() => Filters);
        _renderer.SetTargetFps(TargetFps);
        _renderer.StatsUpdated += s => Ui(() => Stats = s);
        _renderer.Start();
        _overlayWin.SetClickThrough(true);                         // spec: click-through in game mode

        // The surface is created hidden; it becomes visible only via the explicit toggle.
        _overlayVisible = false;
        _overlayWin.Hide();
        _renderer.SetVisible(false);

        OnChanged(nameof(OverlayEnabled));
    }

    /// <summary>Explicit user/hotkey toggle. Refuses to show while the emergency stop is latched.</summary>
    public void ToggleOverlay()
    {
        if (_renderer == null || _overlayWin == null || _selectedMonitor == null) return;
        if (_emergencyHidden && !_overlayVisible) return;          // kill switch must be cleared first
        _overlayVisible = !_overlayVisible;
        if (_overlayVisible) { _overlayWin.Show(_selectedMonitor); _renderer.SetVisible(true); }
        else { _renderer.SetVisible(false); _overlayWin.Hide(); }
        OnChanged(nameof(OverlayEnabled));
    }

    private void SetOverlay(bool visible)
    {
        if (_renderer == null || _overlayWin == null) return;
        _overlayVisible = visible;
        if (visible) { _overlayWin.Show(_selectedMonitor!); _renderer.SetVisible(true); }
        else { _renderer.SetVisible(false); _overlayWin.Hide(); }
    }

    /// <summary>EMERGENCY kill switch (hotkey Ctrl+Alt+End): hides everything instantly.</summary>
    public void EmergencyKillSwitch()
    {
        _emergencyHidden = true;
        SetOverlay(false);
        Watcher?.Dispose(); Watcher = null;                        // stop even polling while disarmed by user panic
        Tray?.ShowBalloon("ARM-Overlay emergency stop", "Overlay hidden and capture stopped. Use the tray or panel to re-enable.");
        SecurityStatus = "EMERGENCY STOP engaged. Click “Re-enable” in the Security tab to resume.";
        OnChanged(nameof(EmergencyBlocked));
        OnChanged(nameof(OverlayEnabled));
    }

    public void ClearEmergencyStop()
    {
        _emergencyHidden = false;
        StartWatcher();
        SecurityStatus = "Protection re-armed.";
        OnChanged(nameof(EmergencyBlocked));
    }

    private void TeardownOverlay()
    {
        _renderer?.Dispose(); _renderer = null;
        _overlayWin?.Dispose(); _overlayWin = null;
        _overlayVisible = false;
    }

    // ================= audio =================

    public void UseSystemLoopback()
    {
        Audio.StartSystemLoopback();
        AudioSourceDescription = Audio.CurrentSourceDescription ?? "System loopback";
        Save();
    }

    public void UseProcessLoopback(AudioSessionInfo s)
    {
        Audio.StartProcessLoopback(s.ProcessId, s.ProcessName);
        AudioSourceDescription = Audio.CurrentSourceDescription ?? s.Display;
        Save();
    }

    public List<AudioSessionInfo> RefreshAudioSessions() => AudioCaptureService.EnumerateActiveSessions();

    // ================= anti-cheat safety =================

    private void StartWatcher()
    {
        if (Watcher != null || !Settings.AntiCheatAutoProtect) return;
        Watcher = new AnticheatWatcher(AnticheatConfig) { Enabled = Settings.AntiCheatAutoProtect };
        Watcher.Triggered += hit => Ui(() => OnAnticheatDetected(hit));
        Watcher.Cleared += () => Ui(() => SecurityStatus = "Risky processes gone — you may re-enable the overlay manually.");
    }

    /// <summary>Spec §«АВТОМАТИЧЕСКОЕ ЗАКРЫТИЕ»: hide overlay, stop capture, notify, log. Never bypasses the AC.</summary>
    private void OnAnticheatDetected(AnticheatHit hit)
    {
        SetOverlay(false);
        Tray?.ShowBalloon(
            "Overlay disabled — anti-cheat detected",
            $"{hit.Entry.AntiCheat} ({hit.ProcessName}) is running. To avoid any risk of a false ban, " +
            "ARM-Overlay stopped capturing and hid its window. Close the game, then re-enable manually.");
        SecurityStatus = $"AUTO-DISABLED: {hit.Entry.AntiCheat} · {hit.ProcessName} (PID {hit.Pid}). " +
                         $"Games: {string.Join(", ", hit.Entry.Games)}";
        OnChanged(nameof(OverlayEnabled));
        Save();
    }

    public void ReloadAnticheatConfig()
    {
        AnticheatConfig = AnticheatConfig.Load(AppSettings.AnticheatListPath);
        Watcher?.UpdateConfig(AnticheatConfig);
    }

    // ================= profiles =================

    public void SaveProfile()
    {
        var p = Settings.GetOrCreateActive();
        p.MonitorDevicePath = _selectedMonitor?.DevicePath;
        p.GlobalIntensity = Engine.GlobalIntensity;
        p.HudEnabled = Engine.HudEnabled;
        p.AudioSource = AudioSourceDescription;
        p.Filters = Filters.Select(ProfileMapper.ToEntry).ToList();
        Settings.Save();
    }

    public void LoadProfileIntoFilters()
    {
        var p = Settings.GetOrCreateActive();
        foreach (var e in p.Filters)
        {
            var f = Filters.FirstOrDefault(x => x.Kind == e.Kind);
            if (f != null) ProfileMapper.Apply(f, e);
        }
        Engine.GlobalIntensity = p.GlobalIntensity;
        Engine.HudEnabled = p.HudEnabled;
        foreach (var f in Filters) f.OnExternalChanged();
    }

    public void ResetAllFilters()
    {
        foreach (var f in Filters)
        {
            f.Enabled = false; f.Intensity = 50; f.Threshold = 0; f.Sensitivity = 1;
            f.AttackMs = 20; f.ReleaseMs = 180; f.BaseValue = 0; f.Blend = BlendMode.Lerp;
            f.Bands.Clear(); f.Bands.Add(FilterRegistry.DefaultBand(f.Kind));
        }
        Engine.Reset();
        SaveProfile();
    }

    private void Save() { try { SaveProfile(); } catch { } }

    private static void Ui(Action a)
    {
        var app = Application.Current;
        if (app?.Dispatcher != null) app.Dispatcher.Invoke(a); else a();
    }

    public void Dispose()
    {
        TeardownOverlay();
        Watcher?.Dispose();
        Hotkeys.Dispose();
        Audio.Dispose();
        Analyzer.Dispose();
        Tray?.Dispose();
    }
}
