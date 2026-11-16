using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ArmOverlay.Core;

namespace ArmOverlay.Capture;

/// <summary>
/// Monitor capture via DXGI Desktop Duplication (IDuplicateOutput). Public API only.
/// Pull model: the render loop calls <see cref="TryAcquireAndCopy"/> once per overlay frame,
/// so we never block the game or DWM — a timeout simply skips processing (adaptive frame drop).
/// A Windows.Graphics.Capture back-end can implement the same IDesktopCapture interface later.
/// </summary>
public sealed class DesktopDuplicationCapture : IDesktopCapture
{
    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _ctx;
    private IDXGIOutputDuplication? _dup;
    private ID3D11Texture2D? _frameTex;
    private volatile bool _paused;

    public event Action<string>? Lost;                    // mode change / secure desktop (UAC/lock) / topology change
    public MonitorInfo Monitor { get; }
    public string BackendName => "Desktop Duplication";
    public ID3D11ShaderResourceView? CurrentFrame { get; private set; }
    public long LastFrameTimestampMs { get; private set; }
    public long DroppedFrames { get; private set; }
    public bool IsRunning => _dup != null && !_paused;

    public DesktopDuplicationCapture(ID3D11Device device, MonitorInfo monitor)
    {
        _device = device;
        _ctx = device.ImmediateContext;
        Monitor = monitor;
    }

    public bool Start()
    {
        Stop();
        using var idxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = idxgiDevice.GetAdapter();
        for (int i = 0; i < adapter.GetOutputCount(); i++)
        {
            using var output = adapter.GetOutput(i);
            var dc = output.Description.DesktopCoordinates;
            if (dc.X == Monitor.X && dc.Y == Monitor.Y && dc.Width == Monitor.Width && dc.Height == Monitor.Height)
            {
                using var output1 = output.QueryInterface<IDXGIOutput1>();
                _dup = output1.DuplicateOutput(_device);
                _paused = false;
                return true;
            }
        }
        Lost?.Invoke("Selected monitor no longer matches a DXGI output (topology/resolution changed?).");
        return false;
    }

    /// <summary>
    /// Non-blocking acquire + GPU→GPU copy into our SRV texture. Returns false when there is
    /// nothing new this tick (timeout) — normal behaviour, counted as an adaptive skip, not an error.
    /// </summary>
    public unsafe bool TryAcquireAndCopy(int timeoutMs = 0)
    {
        if (_dup == null || _paused) return false;

        Result hr = _dup.AcquireNextFrame(timeoutMs, out FrameMetadata1 info, out IntPtr resourcePtr);
        if (hr.Success)
        {
            try
            {
                if (info.LastPresentTime != 0)     // real content update (mouse-only frames report 0)
                {
                    var tex = ComObject.Wrap<ID3D11Texture2D>(resourcePtr);
                    EnsureFrameTexture((int)tex.Description.Width, (int)tex.Description.Height);
                    _ctx.CopyResource(_frameTex!, tex);
                    LastFrameTimestampMs = Environment.TickCount64;
                    return true;
                }
                DroppedFrames++;                    // pointer-shape-only update → nothing to re-render
                return false;
            }
            finally
            {
                _dup.ReleaseFrame();
                if (resourcePtr != IntPtr.Zero) Marshal.Release(resourcePtr);
            }
        }

        int code = hr.Code;
        const int DXGI_ERROR_WAIT_TIMEOUT = unchecked((int)0x887A0027);
        const int DXGI_ERROR_ACCESS_LOST  = unchecked((int)0x887A0026);

        if (code == DXGI_ERROR_WAIT_TIMEOUT) return false;   // nothing new → skip frame
        if (code == DXGI_ERROR_ACCESS_LOST)
        {
            // Display mode change, UAC secure desktop, lock screen, session switch.
            Lost?.Invoke("Capture paused (display mode change or secure desktop). Will auto-resume.");
            _paused = true;
            _dup.Dispose(); _dup = null;
            return false;
        }
        Lost?.Invoke($"Duplication error 0x{code:X8}.");
        return false;
    }

    private void EnsureFrameTexture(int w, int h)
    {
        if (_frameTex != null) return;
        _frameTex = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
            CpuAccessFlags = 0
        });
        CurrentFrame = _device.CreateShaderResourceView(_frameTex);
    }

    public void Pause() => _paused = true;

    public void Resume()
    {
        if (!_paused && _dup != null) return;
        if (Start()) _paused = false;
    }

    public void Stop()
    {
        _dup?.Dispose(); _dup = null;
        CurrentFrame?.Dispose(); CurrentFrame = null;
        _frameTex?.Dispose(); _frameTex = null;
        _paused = false;
    }

    public void Dispose() => Stop();
}

/// <summary>Capture back-end abstraction shared by Desktop Duplication and (future) Windows.Graphics.Capture.</summary>
public interface IDesktopCapture : IDisposable
{
    MonitorInfo Monitor { get; }
    string BackendName { get; }
    ID3D11ShaderResourceView? CurrentFrame { get; }
    long LastFrameTimestampMs { get; }
    long DroppedFrames { get; }
    bool IsRunning { get; }
    event Action<string>? Lost;
    bool Start();
    void Pause();
    void Resume();
    void Stop();
}
