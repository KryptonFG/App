using System.Text.Json.Serialization;

namespace ArmOverlay.Security;

public sealed class AnticheatEntry
{
    [JsonPropertyName("process")] public string Process { get; set; } = "";      // e.g. "vgc.exe"
    [JsonPropertyName("anti cheat")] public string AntiCheat { get; set; } = ""; // display group
    [JsonPropertyName("games")] public List<string> Games { get; set; } = new();
    [JsonPropertyName("action")] public string Action { get; set; } = "AutoDisable"; // AutoDisable | WarnOnly
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public sealed class AnticheatConfig
{
    [JsonPropertyName("version")] public int Version { get; set; } = 1;
    [JsonPropertyName("entries")] public List<AnticheatEntry> Entries { get; set; } = new();

    public static AnticheatConfig Load(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var cfg = JsonSerializer.Deserialize<AnticheatConfig>(File.ReadAllText(path));
                if (cfg != null && cfg.Entries.Count > 0) return cfg;
            }
            catch { /* corrupt file → fall back to defaults, keep user copy for inspection */ }
        }
        var def = Default();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(def, new JsonSerializerOptions { WriteIndented = true }));
        return def;
    }

    public static void Save(AnticheatConfig cfg, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));

    /// <summary>Instance-friendly wrapper around the static Save.</summary>
    public void SaveTo(string path) => Save(this, path);

    /// <summary>Safe default block-list (spec §«АВТОМАТИЧЕСКОЕ ЗАКРЫТИЕ»). Not exhaustive — see README.</summary>
    public static AnticheatConfig Default() => new()
    {
        Entries =
        {
            new() { Process="vgc.exe", AntiCheat="Riot Vanguard", Games={"Valorant","League of Legends","2XKO","Riot Client"} },
            new() { Process="EasyAntiCheat.exe", AntiCheat="EAC", Games={"Apex Legends","Fortnite (some modes)","Rust","Elden Ring","Helldivers 2","BattleBit Remastered","7 Days to Die"} },
            new() { Process="EasyAntiCheat_EOS.exe", AntiCheat="EAC (EOS)", Games={"Fall Guys","Rocket League"} },
            new() { Process="BEService.exe", AntiCheat="BattlEye", Games={"PUBG","Escape from Tarkov","Rainbow Six Siege","DayZ","ARK: Survival Ascended","Fortnite (BattlEye)"} },
            new() { Process="BEClient_x64.exe", AntiCheat="BattlEye", Games={"Destiny 2 (some configs)"} },
            new() { Process="RicochetAntiCheat.exe", AntiCheat="Activision Ricochet", Games={"CoD: Warzone","Modern Warfare II/III","Black Ops Cold War/6"} },
            new() { Process="GameGuard.des", AntiCheat="nProtect GameGuard", Games={"Phantasy Star Online 2"} },
            new() { Process="mhyprot2.sys", AntiCheat="mhyprot2 (HoYoverse)", Games={"Genshin Impact","Honkai: Star Rail","Zenless Zone Zero"} },
            new() { Process="mhyprot3.Sys", AntiCheat="mhyprot3 (HoYoverse)", Games={"Genshin Impact","Honkai: Star Rail"} },
            new() { Process="ByfronService.exe", AntiCheat="Byfron (Roblox)", Games={"Roblox"} },
            new() { Process="IGCCservice.exe", AntiCheat="IndirectGC (Overwatch)", Games={"Overwatch","Overwatch 2"}, Action="WarnOnly" },
            new() { Process="WGCore.exe", AntiCheat="War Thunder anti-cheat", Games={"War Thunder"} },
            new() { Process="UESecureServer.exe", AntiCheat="Squad UESecure", Games={"Squad"} },
            new() { Process="HuntShowdownAntiCheat.exe", AntiCheat="Custom", Games={"Hunt: Showdown"} },
        }
    };
}
