using System.Text.Json;
using System.Text.Json.Serialization;
using ArmOverlay.Rendering;
using ArmOverlay.Core;

namespace ArmOverlay.Core;

/// <summary>Serializable per-filter profile data (FilterSettings itself carries observable state).</summary>
public sealed class FilterProfileEntry
{
    [JsonPropertyName("kind")] public FilterKind Kind { get; set; }
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("intensity")] public double Intensity { get; set; } = 50;
    [JsonPropertyName("threshold")] public double Threshold { get; set; }
    [JsonPropertyName("sensitivity")] public double Sensitivity { get; set; } = 1.0;
    [JsonPropertyName("attackMs")] public double AttackMs { get; set; } = 20;
    [JsonPropertyName("releaseMs")] public double ReleaseMs { get; set; } = 180;
    [JsonPropertyName("baseValue")] public double BaseValue { get; set; }
    [JsonPropertyName("blend")] public BlendMode Blend { get; set; }
    [JsonPropertyName("useMaxOfBands")] public bool UseMaxOfBands { get; set; } = true;
    [JsonPropertyName("bands")] public List<AudioBand> Bands { get; set; } = new();
}

/// <summary>One saved profile: monitor binding + filter state + global options.</summary>
public sealed class Profile
{
    [JsonPropertyName("name")] public string Name { get; set; } = "Default";
    [JsonPropertyName("monitorDevicePath")] public string? MonitorDevicePath { get; set; }
    [JsonPropertyName("targetFps")] public int TargetFps { get; set; } = 60;
    [JsonPropertyName("globalIntensity")] public double GlobalIntensity { get; set; } = 1.0;
    [JsonPropertyName("hudEnabled")] public bool HudEnabled { get; set; }
    [JsonPropertyName("clickThrough")] public bool ClickThrough { get; set; } = true;
    [JsonPropertyName("audioSource")] public string AudioSource { get; set; } = "system"; // or "pid:<id>"
    [JsonPropertyName("filters")] public List<FilterProfileEntry> Filters { get; set; } = new();
}

/// <summary>Whole-application settings store (profiles + hotkeys), JSON under %APPDATA%\ARM-Overlay.</summary>
public sealed class AppSettings
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("activeProfile")] public string ActiveProfile { get; set; } = "Default";
    [JsonPropertyName("hotkeyToggleOverlay")] public string HotkeyToggleOverlay { get; set; } = "Ctrl+Alt+O";
    [JsonPropertyName("hotkeyEmergencyHide")] public string HotkeyEmergencyHide { get; set; } = "Ctrl+Alt+End";
    [JsonPropertyName("hotkeyTogglePanel")] public string HotkeyTogglePanel { get; set; } = "Ctrl+Alt+F9";
    [JsonPropertyName("antiCheatAutoProtect")] public bool AntiCheatAutoProtect { get; set; } = true;
    [JsonPropertyName("profiles")] public List<Profile> Profiles { get; set; } = new();

    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public static string StoreDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ARM-Overlay");
    public static string SettingsPath => Path.Combine(StoreDirectory, "settings.json");
    public static string AnticheatListPath => Path.Combine(StoreDirectory, "anticheat_list.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath));
                if (s != null && s.Profiles.Count > 0) return s;
            }
        }
        catch { /* corrupt → defaults */ }
        var def = Default();
        def.Save();
        return def;
    }

    public void Save()
    {
        Directory.CreateDirectory(StoreDirectory);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, Opts));
    }

    public Profile GetOrCreateActive()
    {
        var p = Profiles.FirstOrDefault(x => x.Name == ActiveProfile);
        if (p == null) { p = new Profile { Name = ActiveProfile }; Profiles.Add(p); }
        return p;
    }

    private static AppSettings Default() => new()
    {
        Profiles = { new Profile { Name = "Default" } }
    };
}

/// <summary>Converts between live FilterSettings objects and serialised profile entries.</summary>
public static class ProfileMapper
{
    public static FilterProfileEntry ToEntry(FilterSettings s) => new()
    {
        Kind = s.Kind, Enabled = s.Enabled, Intensity = s.Intensity, Threshold = s.Threshold,
        Sensitivity = s.Sensitivity, AttackMs = s.AttackMs, ReleaseMs = s.ReleaseMs,
        BaseValue = s.BaseValue, Blend = s.Blend, UseMaxOfBands = s.UseMaxOfBands,
        Bands = s.Bands.ToList(),
    };

    public static void Apply(FilterSettings target, FilterProfileEntry e)
    {
        target.Enabled = e.Enabled; target.Intensity = e.Intensity; target.Threshold = e.Threshold;
        target.Sensitivity = e.Sensitivity; target.AttackMs = e.AttackMs; target.ReleaseMs = e.ReleaseMs;
        target.BaseValue = e.BaseValue; target.Blend = e.Blend; target.UseMaxOfBands = e.UseMaxOfBands;
        target.Bands.Clear();
        foreach (var b in e.Bands) target.Bands.Add(b);
        if (target.Bands.Count == 0) target.Bands.Add(FilterRegistry.DefaultBand(target.Kind));
    }
}
