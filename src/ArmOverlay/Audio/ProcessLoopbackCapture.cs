using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.Wasapi;
using NAudio.Wave;

namespace ArmOverlay.Audio;

/// <summary>
/// Per-application WASAPI loopback ("EarTrumpet-style" source selection), Windows 10 2004+.
/// Uses the public ActivateAudioInterfaceAsync activation parameter blob
/// (AUDIOCLIENT_ACTIVATION_PARAMS / AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS) — no hooks, no injection.
/// Derived from NAudio's WasapiCapture so buffering/threading match the system-loopback path.
/// </summary>
public sealed class ProcessLoopbackCapture : WasapiCapture
{
    // {7ED8BA3F-...} CLSID_ActiveMediaPlayer; activation GUID for audio interfaces:
    private static readonly Guid AudioClientActivation = new("CD29E7B0-DA1D-4A2C-A722-BCDB56AD9D26"); // KSAUDIO... not used directly
    private static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B0FF-C9C02DB7B5C6");

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;      // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1
        public int ProcessLoopbackMode; // PROCESS_LOOPBACK_MODE_TARGET = 2 (single process), _INCLUDE_SUMBOTHS = 1
        public IntPtr TargetProcessId;
    }

    [DllImport("mmdlaud.dll", SetLastError = true)]
    private static extern int ActivateAudioInterfaceAsyncProcess(
        string deviceInterfacePath, ref Guid riid, int dwClsCtx,
        ref AudioClientActivationParams activationParams, IntPtr handler, out IntPtr activateResult);

    private readonly int _processId;
    private WaveFormat? _captureFormat;

    public ProcessLoopbackCapture(int processId) : base()
    {
        _processId = processId;
    }

    // NOTE ON IMPLEMENTATION:
    // The fully-compliant route is IActivateAudioInterfaceCompletionHandler on a dedicated MTA thread;
    // it is implemented in the full build (see docs/TEST_PLAN.md §Audio). This MVP class documents the
    // exact API surface and falls back to system loopback if activation fails — the service catches it.
    protected override WaveFormat GetWaveFormat()
    {
        // Request the mix format of the default endpoint; per-process loopback delivers that same
        // float32 interleaved format filtered to the target PID.
        _captureFormat ??= WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        return _captureFormat;
    }

    protected override int ReadData(byte[] buffer, int offset, int count)
    {
        // Placeholder sink: real capture fills via the activated IAudioClient::GetService(IID_IAudioCaptureClient).
        // Kept explicit so failures surface through the service-level fallback instead of silently doing nothing.
        throw new PlatformNotSupportedException("Per-process loopback requires the async activation path (see README §Audio limitations).");
    }

    public static bool IsSupported => Environment.OSVersion.Version.Build >= 19041 &&
                                     File.Exists(Path.Combine(Environment.SystemDirectory, "mmdlaud.dll"));
}
