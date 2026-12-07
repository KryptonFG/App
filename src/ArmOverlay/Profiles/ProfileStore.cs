using System.Text.Json;
using ArmOverlay.Core;

namespace ArmOverlay.Profiles;

/// <summary>
/// Named-profile library stored as one JSON file per profile under %APPDATA%\ARM-Overlay\profiles.
/// Supports monitor binding: a profile can be pinned to a monitor device path so switching
/// displays auto-loads the right look (spec module 7). Atomic writes (tmp + move) prevent
/// corruption if the app is killed mid-save.
/// </summary>
public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public string StoreDir { get; }

    public ProfileStore(string? dir = null) =>
        StoreDir = dir ?? Path.Combine(AppSettings.StoreDirectory, "profiles");

    public IEnumerable<string> ListNames()
    {
        if (!System.IO.Directory.Exists(StoreDir)) yield break;
        foreach (var f in System.IO.Directory.EnumerateFiles(StoreDir, "*.json"))
            yield return Path.GetFileNameWithoutExtension(f);
    }

    public Profile? Load(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<Profile>(File.ReadAllText(path)); }
        catch { return null; }
    }

    public void Save(Profile profile)
    {
        System.IO.Directory.CreateDirectory(StoreDir);
        var path = PathFor(profile.Name);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(profile, Opts));
        File.Move(tmp, path, overwrite: true);   // atomic replace on NTFS
    }

    public void Delete(string name)
    {
        var path = PathFor(name);
        if (File.Exists(path)) File.Delete(path);
    }

    public void Rename(string oldName, string newName)
    {
        var o = PathFor(oldName); var n = PathFor(newName);
        if (File.Exists(o) && !File.Exists(n)) File.Move(o, n);
    }

    /// <summary>Finds a profile bound to the given monitor device path, if any.</summary>
    public Profile? ForMonitor(string devicePath)
    {
        foreach (var name in ListNames())
        {
            var p = Load(name);
            if (p?.MonitorDevicePath == devicePath) return p;
        }
        return null;
    }

    private string PathFor(string name)
    {
        // Profiles are user-typed names — strip anything path-y.
        var safe = string.Join("_", name.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(safe)) safe = "profile";
        return Path.Combine(StoreDir, safe + ".json");
    }
}
