using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ArmOverlay.Security;

public sealed record AnticheatHit(AnticheatEntry Entry, string ProcessName, int Pid, DateTime DetectedAt);

/// <summary>
/// Background process watcher. Uses ONLY public enumeration APIs (Toolhelp32Snapshot /
/// CreateToolhelp32Snapshot+Process32Next and a Process.GetProcesses fallback). It never opens
/// handles to other processes with read/write access, never injects, never scans memory.
/// When a listed anti-cheat process appears: raise Triggered → AppViewModel immediately tears the
/// overlay down BEFORE the anti-cheat could ever see an active overlay window.
/// </summary>
public sealed class AnticheatWatcher : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32First(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool Process32Next(IntPtr snap, ref PROCESSENTRY32 e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage, th32ProcessID, th32DefaultHeapID, th32ModuleID;
        public uint cntThreads, th32ParentProcessID, pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    private const uint TH32CS_SNAPPROCESS = 2;

    private readonly Thread _thread;
    private volatile bool _running;
    private AnticheatConfig _config;
    private readonly HashSet<string> _watched;   // lowercase exe names

    /// <summary>Fired on first detection of any watched process (also re-fired if new ones appear).</summary>
    public event Action<AnticheatHit>? Triggered;
    /// <summary>Fired when all previously-detected watched processes have exited.</summary>
    public event Action? Cleared;

    public IReadOnlyList<AnticheatHit> ActiveHits { get; private set; } = Array.Empty<AnticheatHit>();
    public List<string> Log { get; } = new();     // ring buffer of trigger events for the Security tab
    public bool Enabled { get; set; } = true;

    public AnticheatWatcher(AnticheatConfig config)
    {
        _config = config;
        _watched = BuildSet(config);
        _thread = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "ARM-AntiCheatWatch" };
        _running = true;
        _thread.Start();
    }

    private static HashSet<string> BuildSet(AnticheatConfig c) =>
        new(c.Entries.Select(e => e.Process.ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

    public void UpdateConfig(AnticheatConfig config)
    {
        _config = config;
        lock (_watched) { _watched.Clear(); foreach (var s in BuildSet(config)) _watched.Add(s); }
    }

    private void Loop()
    {
        var current = new Dictionary<string, AnticheatHit>(StringComparer.OrdinalIgnoreCase);
        while (_running)
        {
            try
            {
                if (Enabled)
                {
                    foreach (var (name, pid) in EnumerateProcesses())
                    {
                        bool isWatched;
                        lock (_watched) isWatched = _watched.Contains(name);
                        if (!isWatched || current.ContainsKey(name)) continue;

                        var entry = _config.Entries.First(e => e.Process.Equals(name, StringComparison.OrdinalIgnoreCase));
                        var hit = new AnticheatHit(entry, name, pid, DateTime.Now);
                        current[name] = hit;
                        lock (Log) { Log.Insert(0, $"{hit.DetectedAt:HH:mm:ss} — detected {name} ({entry.AntiCheat}: {string.Join(", ", entry.Games)})"); if (Log.Count > 200) Log.RemoveAt(Log.Count - 1); }
                        ActiveHits = current.Values.ToList();
                        if (entry.Action.Equals("AutoDisable", StringComparison.OrdinalIgnoreCase))
                            Triggered?.Invoke(hit);       // hard stop: hide overlay + stop capture NOW
                        else
                            Triggered?.Invoke(hit);       // WarnOnly handled by subscriber
                    }

                    // prune exited processes
                    var alive = new HashSet<string>(EnumerateProcesses().Select(p => p.name), StringComparer.OrdinalIgnoreCase);
                    bool changed = false;
                    foreach (var k in current.Keys.ToList())
                        if (!alive.Contains(k)) { current.Remove(k); changed = true; }
                    if (changed)
                    {
                        ActiveHits = current.Values.ToList();
                        if (current.Count == 0) Cleared?.Invoke();
                    }
                }
            }
            catch { /* watcher must never crash the app */ }

            // 1 s poll — cheap snapshot scan, BelowNormal priority, no spin-wait.
            for (int i = 0; i < 10 && _running; i++) Thread.Sleep(100);
        }
    }

    /// <summary>Toolhelp32 snapshot enumeration (public API). Falls back to Process.GetProcesses().</summary>
    private static IEnumerable<(string name, int pid)> EnumerateProcesses()
    {
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap != IntPtr.Zero && snap != unchecked((IntPtr)(-1)))
        {
            try
            {
                var e = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
                if (Process32First(snap, ref e))
                {
                    do { yield return (e.szExeFile, (int)e.th32ProcessID); }
                    while (Process32Next(snap, ref e));
                }
                yield break;
            }
            finally { CloseHandle(snap); }
        }
        foreach (var p in Process.GetProcesses())
        {
            string n = "?";
            try { n = p.ProcessName + ".exe"; } catch { }
            yield return (n, p.Id);
        }
    }

    public void Dispose() => _running = false;
}
