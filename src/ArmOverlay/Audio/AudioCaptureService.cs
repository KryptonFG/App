using System.Runtime.InteropServices;
using System.Text;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi;

namespace ArmOverlay.Audio;

public sealed record AudioSessionInfo(int ProcessId, string ProcessName, string SessionId, bool IsSystem)
{
    public string Display => IsSystem ? "System mix (all apps)" : $"{ProcessName} (PID {ProcessId})";
}

/// <summary>
/// WASAPI capture service. Two modes:
///  • System loopback on the default render device (WasapiLoopbackCapture).
///  • Per-application loopback via ActivateAudioInterfaceAsync + CLSID_AudioSessionDispositionOverride-style
///    "process loopback" (Windows 10 2004+ / KSATTRIBUTE_LOOPBACK_MODE_PER_SESSION_MODE), the EarTrumpet-like mode.
/// Only public Core Audio APIs are used — no hooks, no injection.
/// Feeds samples into <see cref="AudioAnalyzer"/> on the audio thread; latency stays well under the 50 ms A/V target.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private readonly AudioAnalyzer _analyzer;
    private WasapiCapture? _capture;
    private WasapiLoopbackCapture? _sysCapture;
    private ProcessLoopbackCapture? _procCapture;
    private volatile bool _running;

    public event Action<string>? Error;
    public string? CurrentSourceDescription { get; private set; }

    public AudioCaptureService(AudioAnalyzer analyzer) => _analyzer = analyzer;

    /// <summary>List applications currently producing audio on the default render endpoint.</summary>
    public static List<AudioSessionInfo> EnumerateActiveSessions()
    {
        try { return EnumerateViaCom(); }
        catch { return new List<AudioSessionInfo>(); }
    }

    /// <summary>Direct IMMDevice/AudioSessionManagement enumeration (public COM interfaces only).</summary>
    private static List<AudioSessionInfo> EnumerateViaCom()
    {
        var result = new List<AudioSessionInfo>();
        var enumeratorObj = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObjectShim();
        if (enumeratorObj.GetDefaultAudioEndpoint((int)DataFlow.Render, (int)DeviceRole.Multimedia, out var device) != 0)
            return result;
        object? asmObj = null;
        try
        {
            if (device.Activate(AudioSessionManager2Id, (int)CLSCTX.CLSCTX_INPROC_SERVER, IntPtr.Zero, out asmObj) != 0
                || asmObj is not IAudioSessionManager2 asm)
                return result;

            if (asm.GetSessionEnumerator(out var se) != 0) return result;
            se.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                if (se.GetSessionControl2(i, out var sc) != 0 || sc == null) continue;
                sc.GetProcessId(out uint pid);
                sc.IsSystemSoundsSession(out int isSys);
                if ((int)pid == 0 && isSys == 0) continue;   // cross-process / expired session
                string name = isSys != 0 ? "System Sounds" : "Unknown";
                if (isSys == 0) { try { name = System.Diagnostics.Process.GetProcessById((int)pid).ProcessName; } catch { } }
                result.Add(new AudioSessionInfo((int)pid, name, i.ToString(), false));
            }
        }
        finally
        {
            if (asmObj != null) Marshal.ReleaseComObject(asmObj);
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(enumeratorObj);
        }
        return result;
    }

    private static readonly Guid AudioSessionManager2Id =
        new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    public void StartSystemLoopback()
    {
        Stop();
        _sysCapture = new WasapiLoopbackCapture();
        _capture = _sysCapture;
        HookEvents(_sysCapture);
        _sysCapture.StartRecording();
        _running = true;
        CurrentSourceDescription = $"System loopback · {_sysCapture.DeviceFriendlyName} · {_sysCapture.WaveFormat.SampleRate} Hz";
    }

    /// <summary>Per-process loopback (Windows 10 2004+). Falls back to system loopback with a warning if unavailable.</summary>
    public void StartProcessLoopback(int processId, string processName)
    {
        Stop();
        try
        {
            _procCapture = new ProcessLoopbackCapture(processId);
            _procCapture.DataAvailable += OnData;
            _procCapture.RecordingStopped += (_, _) => { };
            _capture = _procCapture;
            _procCapture.StartRecording();
            _running = true;
            CurrentSourceDescription = $"Process loopback · {processName} (PID {processId})";
        }
        catch (Exception ex)
        {
            Error?.Invoke($"Per-app capture unavailable ({ex.Message}). Falling back to system loopback.");
            StartSystemLoopback();
        }
    }

    private void HookEvents(WasapiCapture c)
    {
        c.DataAvailable += OnData;
        c.RecordingStopped += (_, e) =>
        {
            if (_running && e.Exception != null)
                Error?.Invoke("Audio capture stopped: " + e.Exception.Message);
        };
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (!_running || e.BytesRecorded == 0 || _capture == null) return;
        int channels = _capture.WaveFormat.Channels;
        int floatCount = e.BytesRecorded / 4;
        Span<float> buf = floatCount <= 4096 ? stackalloc float[floatCount] : new float[floatCount];
        for (int i = 0; i < floatCount; i++)
            buf[i] = BitConverter.ToSingle(e.Buffer, i * 4);
        _analyzer.SetSampleRate(_capture.WaveFormat.SampleRate);
        _analyzer.Process(buf, channels);
    }

    public void Stop()
    {
        _running = false;
        if (_capture != null)
        {
            try { _capture.StopRecording(); _capture.Dispose(); } catch { }
            _capture = null;
        }
        _sysCapture = null; _procCapture = null;
        _analyzer.Reset();
        CurrentSourceDescription = null;
    }

    public void Dispose() => Stop();
}

// ---- Minimal COM shims for session enumeration (public endpoints from the Windows SDK) ----
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
internal class MMDeviceEnumeratorComObjectShim { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
}

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig] int Activate([MarshalAs(UnmanagedType.LPStruct)] Guid iid, int dwClsContext,
                               IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionManager2
{
    int NotImpl0(); int NotImpl1();
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator2Shim sessionEnum);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionEnumerator2Shim
{
    [PreserveSig] int GetCount(out int sessionCount);
    [PreserveSig] int GetSession(int index, out ISimpleAudioVolume session);
    [PreserveSig] int GetSessionControl2(int index, out IAudioSessionControl2Shim? session);
}

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioSessionControl2Shim
{
    int NotImpl0(); int NotImpl1(); int NotImpl2(); int NotImpl3(); int NotImpl4();
    [PreserveSig] int GetProcessId(out uint processId);
    [PreserveSig] int IsSystemSoundsSession(out int flag);
}
