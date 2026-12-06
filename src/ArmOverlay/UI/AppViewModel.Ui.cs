using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using ArmOverlay.Audio;
using ArmOverlay.Core;
using ArmOverlay.Filters;
using ArmOverlay.Profiles;
using ArmOverlay.Rendering;
using ArmOverlay.Security;

namespace ArmOverlay.UI;

/// <summary>
/// View-model extensions consumed by MainWindow.xaml: filter cards, commands, profile list and
/// security-tab bindings. Split out of AppViewModel (partial) to keep each file focused; all
/// runtime services still live there. UI-thread only — background events are marshalled in the
/// base class via Ui(...).
/// </summary>
public partial class AppViewModel
{
    // ---------- filters tab ----------
    public ObservableCollection<FilterCard> FilterCards { get; } = new();
    public List<FilterCategory> FilterCategories { get; } = new();
    public List<BlendMode> BlendModeValues { get; } = Enum.GetValues<BlendMode>().ToList();

    private FilterCategory? _selectedCategory;
    public FilterCategory? SelectedCategory
    {
        get => _selectedCategory;
        set { _selectedCategory = value; OnChanged(); RebuildVisibleCards(); }
    }

    private string _newProfileName = "New profile";
    public string NewProfileName { get => _newProfileName; set { _newProfileName = value; OnChanged(); } }

    private bool _bindProfileToMonitor = true;
    public bool BindProfileToMonitor { get => _bindProfileToMonitor; set { _bindProfileToMonitor = value; OnChanged(); } }

    // ---------- audio tab ----------
    public ObservableCollection<AudioSessionInfo> AudioSessions { get; } = new();
    private AudioSessionInfo? _selectedAudioSession;
    public AudioSessionInfo? SelectedAudioSession { get => _selectedAudioSession; set { _selectedAudioSession = value; OnChanged(); } }

    private bool _useSystemLoopbackSelected = true;
    public bool UseSystemLoopbackSelected { get => _useSystemLoopbackSelected; set { _useSystemLoopbackSelected = value; OnChanged(); } }

    private bool _useProcessLoopbackSelected;
    public bool UseProcessLoopbackSelected { get => _useProcessLoopbackSelected; set { _useProcessLoopbackSelected = value; OnChanged(); } }

    public List<int> FftSizes { get; } = new() { 1024, 2048 };
    private int _fftSize = 2048;
    public int FftSize { get => _fftSize; set { _fftSize = value; Analyzer.SetFftSize(value); OnChanged(); Save(); } }

    public double NoiseGate
    {
        get => Analyzer.NoiseGate;
        set { Analyzer.NoiseGate = Math.Clamp(value, 0, 0.5); OnChanged(); Save(); }
    }

    public double MasterGain
    {
        get => Analyzer.Sensitivity;
        set { Analyzer.Sensitivity = Math.Clamp(value, 0.1, 8); OnChanged(); Save(); }
    }

    /// <summary>RMS level for the Audio-tab meter (polled at ~30 Hz, not per-sample).</summary>
    public double RmsLevel => CurrentSpectrum?.Rms ?? 0;

    // ---------- overlay tab ----------
    public List<int> FpsOptions { get; } = new() { 30, 60, 90, 120, 144 };

    public bool HudEnabled
    {
        get => Engine.HudEnabled;
        set { Engine.HudEnabled = value; OnChanged(); Save(); }
    }

    // ---------- security tab ----------
    public bool AntiCheatAutoProtect
    {
        get => Settings.AntiCheatAutoProtect;
        set
        {
            Settings.AntiCheatAutoProtect = value;
            if (Watcher != null) Watcher.Enabled = value; else if (value) StartWatcher();
            SecurityStatus = value ? "Protection armed — no risky processes detected."
                                   : "Auto-protection DISABLED by user — overlay will run over anti-cheat titles at your own risk.";
            OnChanged(); Save();
        }
    }

    public IReadOnlyList<AnticheatHit> ActiveHits => Watcher?.ActiveHits ?? Array.Empty<AnticheatHit>();
    public ObservableCollection<string> SecurityLog { get; } = new();

    private string _anticheatListJson = "";
    public string AnticheatListJson
    {
        get
        {
            if (string.IsNullOrEmpty(_anticheatListJson))
                _anticheatListJson = SafeRead(AppSettings.AnticheatListPath);
            return _anticheatListJson;
        }
        set { _anticheatListJson = value; OnChanged(); }
    }

    // ---------- profiles tab ----------
    public ProfileStore Profiles { get; } = new();
    public ObservableCollection<string> ProfileNames { get; } = new();
    private string? _selectedProfileName;
    public string? SelectedProfileName { get => _selectedProfileName; set { _selectedProfileName = value; OnChanged(); } }

    // ---------- commands ----------
    public RelayCommand ToggleOverlayCommand { get; }
    public RelayCommand EmergencyStopCommand { get; }
    public RelayCommand ClearEmergencyCommand { get; }
    public RelayCommand RefreshMonitorsCommand { get; }
    public RelayCommand RefreshSessionsCommand { get; }
    public RelayCommand ApplyAudioSourceCommand { get; }
    public RelayCommand TestToneCommand { get; }
    public RelayCommand ResetFiltersCommand { get; }
    public RelayCommand OpenAddFilterCommand { get; }
    public RelayCommand SaveAsProfileCommand { get; }
    public RelayCommand LoadProfileCommand { get; }
    public RelayCommand DeleteProfileCommand { get; }
    public RelayCommand EnableMvpPresetCommand { get; }
    public RelayCommand SaveAnticheatListCommand { get; }
    public RelayCommand RestoreAnticheatDefaultsCommand { get; }

    static AppViewModel() { }   // partial-class anchor

    /// <summary>Call once from the primary ctor after services exist.</summary>
    private void InitUiLayer()
    {
        // Categories (left rail). MVP five first, then the extended pipeline-complete set.
        FilterCategories = new List<FilterCategory>
        {
            new("All",              "▦", Enum.GetValues<FilterKind>().Where(k => k != FilterKind.KindCount).ToArray()),
            new("MVP core",         "★", FilterRegistry.MvpDefaults),
            new("Colour",           "🎨", new[] { FilterKind.Saturation, FilterKind.HueShift, FilterKind.Temperature, FilterKind_gamma(), FilterKind.Colorblind }),
            new("Light & glow",     "☀", new[] { FilterKind.Brightness, FilterKind.Contrast, FilterKind.Bloom, FilterKind.NightMode }),
            new("Detail & edges",   "◇", new[] { FilterKind.Sharpen, FilterKind.Blur, FilterKind.EdgeDetect, FilterKind.Posterize, FilterKind.Pixelate }),
            new("Retro & effects",  "📼", new[] { FilterKind.Vignette, FilterKind.ChromaticAberration, FilterKind.FilmGrain, FilterKind.Scanlines, FilterKind.WaveDistortion }),
        };
        foreach (var f in Filters) FilterCards.Add(new FilterCard(f));
        SelectedCategory = FilterCategories[1];          // MVP category pre-selected
        RefreshProfiles();
        RefreshSessionsIntoUi();

        ToggleOverlayCommand      = new(() => ToggleOverlay());
        EmergencyStopCommand      = new(EmergencyKillSwitch);
        ClearEmergencyCommand     = new(ClearEmergencyStop);
        RefreshMonitorsCommand    = new(RefreshMonitors);
        RefreshSessionsCommand    = new(RefreshSessionsIntoUi);
        ApplyAudioSourceCommand   = new(ApplyAudioSource);
        TestToneCommand           = new(PlayTestTone);
        ResetFiltersCommand       = new(ResetAllFilters);
        OpenAddFilterCommand      = new(() => { SelectedCategory = FilterCategories[0]; });
        SaveAsProfileCommand      = new(SaveAsProfile);
        LoadProfileCommand        = new(LoadSelectedProfile);
        DeleteProfileCommand      = new(DeleteSelectedProfile);
        EnableMvpPresetCommand    = new(EnableMvpPreset);
        SaveAnticheatListCommand  = new(SaveAnticheatList);
        RestoreAnticheatDefaultsCommand = new(RestoreAnticheatDefaults);

        // Wire tray menu callbacks to the same actions as hotkeys.
        if (TrayHost != null)
        {
            TrayHost.IsOverlayOn = () => _overlayVisible;
            TrayHost.ToggleOverlayRequested = () => ToggleOverlay();
            TrayHost.EmergencyStopRequested = () => EmergencyKillSwitch();
        }

        // Push per-filter drive values + band meters to the UI at 20 Hz (cheap, dispatcher-bound).
        var t = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(50),
            Dispatcher = Application.Current?.Dispatcher
                         ?? System.Windows.Threading.Dispatcher.CurrentDispatcher
        };
        t.Tick += (_, _) => UdpateLiveMeters();
        t.Start();
    }

    private static FilterKind FilterKind_gamma() => FilterKind.Gamma;   // readability helper

    /// <summary>Optional tray host set by App after creating its message window.</summary>
    public TrayMessageWindow? TrayHost { get; set; }

    private void UdpateLiveMeters()
    {
        var drives = Engine.LastDrives;                       // kind → smoothed drive
        foreach (var card in FilterCards)
            card.Drive = drives.TryGetValue(card.Settings.Kind, out float d) ? d : 0f;
        foreach (var m in BandMeters)
            m.Level = CurrentSpectrum is { } s && (int)m.Band < s.Bands.Length ? s.Bands[(int)m.Band] : 0;
        OnPropertyChangedFor(nameof(RmsLevel));
    }

    private void OnPropertyChangedFor(string name) => OnChanged(name);

    // ---------- visible-card filtering ----------
    private readonly HashSet<FilterKind> _extraVisible = new();   // "Add filter" reveals extras

    public ObservableCollection<FilterCard> VisibleFilterCards { get; } = new();

    private void RebuildVisibleCards()
    {
        var kinds = SelectedCategory?.Kinds ?? Array.Empty<FilterKind>();
        VisibleFilterCards.Clear();
        foreach (var card in FilterCards)
        {
            bool show = kinds.Contains(card.Settings.Kind)
                     || (SelectedCategory == FilterCategories[0] && (card.Settings.Enabled || _extraVisible.Contains(card.Settings.Kind)));
            if (show) VisibleFilterCards.Add(card);
        }
    }

    // ---------- audio apply ----------
    private void ApplyAudioSource()
    {
        if (UseProcessLoopbackSelected && SelectedAudioSession is { IsSystem: false } s)
            UseProcessLoopback(s);
        else
            UseSystemLoopback();
    }

    private void RefreshSessionsIntoUi()
    {
        try
        {
            var list = RefreshAudioSessions();
            AudioSessions.Clear();
            foreach (var s in list) AudioSessions.Add(s);
            SelectedAudioSession ??= AudioSessions.FirstOrDefault(x => !x.IsSystem) ?? AudioSessions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            AudioSourceDescription = "⚠ session enumeration failed: " + ex.Message;
        }
    }

    private void PlayTestTone()
    {
        // 10-second 40 Hz → 12 kHz logarithmic sweep rendered offline into the analyzer, so users
        // can watch every band light up in order without touching their real audio graph.
        _ = Task.Run(() =>
        {
            const int sr = 48000; float[] buf = new float[sr / 20];   // 50 ms chunks
            double phase = 0;
            for (int chunk = 0; chunk < 200; chunk++)
            {
                double t0 = chunk * (buf.Length / (double)sr);
                double f0 = 40 * Math.Pow(12000.0 / 40.0, t0 / 10.0);
                for (int i = 0; i < buf.Length; i++)
                {
                    double tt = t0 + i / (double)sr;
                    double f = 40 * Math.Pow(12000.0 / 40.0, tt / 10.0);
                    phase += 2 * Math.PI * f / sr;
                    buf[i] = (float)(0.7 * Math.Sin(phase) * Math.Clamp((10 - tt) / 1.0, 0, 1));
                }
                Analyzer.Process(buf, 1);
                Thread.Sleep(40);
            }
            Ui(() => AudioSourceDescription += " · test sweep done");
        });
    }

    // ---------- profiles ----------
    private void RefreshProfiles()
    {
        ProfileNames.Clear();
        foreach (var n in Profiles.ListNames().OrderBy(x => x)) ProfileNames.Add(n);
        if (!ProfileNames.Contains(Settings.ActiveProfile)) ProfileNames.Add(Settings.ActiveProfile);
        SelectedProfileName ??= Settings.ActiveProfile;
    }

    private void SaveAsProfile()
    {
        var name = string.IsNullOrWhiteSpace(NewProfileName) ? "profile-" + DateTime.Now.ToString("yyyyMMdd-HHmm") : NewProfileName.Trim();
        SaveProfile();                                    // writes active profile in settings.json
        var p = Settings.GetOrCreateActive();
        p.Name = name;
        if (!BindProfileToMonitor) p.MonitorDevicePath = null;
        Profiles.Save(p);
        Settings.ActiveProfile = name;
        Settings.Save();
        RefreshProfiles();
        StatusLine = $"Profile “{name}” saved" + (BindProfileToMonitor && p.MonitorDevicePath != null ? " (bound to monitor)" : "");
    }

    private void LoadSelectedProfile()
    {
        if (string.IsNullOrEmpty(SelectedProfileName)) return;
        var p = Profiles.Load(SelectedProfileName);
        if (p == null) { StatusLine = "Profile not found on disk."; return; }
        Settings.ActiveProfile = p.Name;
        Settings.GetOrCreateActive().TargetFps = p.TargetFps;
        LoadProfileIntoFilters();
        TargetFps = p.TargetFps;
        SetAudioSourceFromProfile(p);
        Save();
        StatusLine = $"Loaded profile “{p.Name}”.";
    }

    private void DeleteSelectedProfile()
    {
        if (string.IsNullOrEmpty(SelectedProfileName) || SelectedProfileName == "Default") return;
        Profiles.Delete(SelectedProfileName);
        if (Settings.ActiveProfile == SelectedProfileName) Settings.ActiveProfile = "Default";
        SelectedProfileName = null;
        RefreshProfiles();
        Save();
    }

    private void EnableMvpPreset()
    {
        foreach (var k in FilterRegistry.MvpDefaults)
        {
            var f = Filters.First(x => x.Kind == k);
            f.Enabled = true;
            _extraVisible.Add(k);
        }
        SelectedCategory = FilterCategories[1];
        StatusLine = "MVP preset on: bass→brightness/vignette, mids→contrast/saturation, highs→hue.";
    }

    // ---------- anticheat list editing ----------
    private void SaveAnticheatList()
    {
        try
        {
            File.WriteAllText(AppSettings.AnticheatListPath, AnticheatListJson);
            ReloadAnticheatConfig();
            StatusLine = "Anti-cheat list saved & reloaded.";
        }
        catch (Exception ex) { StatusLine = "⚠ Could not save list: " + ex.Message; }
    }

    private void RestoreAnticheatDefaults()
    {
        AnticheatConfig.Default().SaveTo(AppSettings.AnticheatListPath);
        ReloadAnticheatConfig();
        _anticheatListJson = SafeRead(AppSettings.AnticheatListPath);
        OnChanged(nameof(AnticheatListJson));
        StatusLine = "Anti-cheat list restored to defaults.";
    }

    private static string SafeRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : ""; } catch { return ""; }
    }
}

/// <summary>Band meter row bound to the spectrum side panel.</summary>
public sealed class BandMeter : INotifyPropertyChanged
{
    public AudioBand Band { get; }
    public string Label => AudioBandInfo.Names[(int)Band];
    private float _level;
    public float Level { get => _level; set { if (Math.Abs(_level - value) > 0.004f) { _level = value; OnChanged(); } } }
    public BandMeter(AudioBand b) => Band = b;
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
