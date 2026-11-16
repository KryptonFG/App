using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using ArmOverlay.Audio;
using ArmOverlay.Capture;
using ArmOverlay.Core;
using ArmOverlay.Filters;
using System.Runtime.CompilerServices;
using Vortice.Mathematics;

namespace ArmOverlay.Rendering;

/// <summary>Runtime stats surfaced to the UI performance panel.</summary>
public sealed record OverlayStats(
    double OverlayFps, double GpuMsPerFrame, long DroppedFrames,
    int ActiveFilters, float AudioLevel, bool CaptureAlive, string Backend);

/// <summary>
/// Owns the D3D11 device + swap chain hosted by the borderless topmost overlay window and runs
/// the render loop on a dedicated NORMAL-priority background thread. No spin-wait: the loop
/// blocks on DXGI's frame-latency waitable object (event-driven pacing), and skips work entirely
/// while hidden or when capture has nothing new — the game/DWM queue is never blocked.
/// Pipeline: capture SRV → one fullscreen-triangle PS pass (entire filter chain) → Present(1 vsync).
/// </summary>
public sealed unsafe class OverlayRenderer : IDisposable
{
    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _ctx = null!;
    private IDXGISwapChain1? _swap;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11VertexShader? _vs;
    private ID3D11PixelShader? _ps;
    private ID3D11Buffer? _cb;
    private ID3D11SamplerState? _sampler;
    private IntPtr _waitable = IntPtr.Zero;
    [ThreadStatic] private static byte[]? s_MapScratch;

    private readonly FilterEngine _engine;
    private readonly AudioAnalyzer _analyzer;
    private Func<IReadOnlyList<FilterSettings>> _filtersProvider = () => Array.Empty<FilterSettings>();
    private MonitorInfo _monitor = null!;
    private IDesktopCapture? _capture;

    private Thread? _loopThread;
    private volatile bool _running;
    private volatile bool _visible = true;      // false while emergency-hidden → zero GPU work
    private int _targetFps = 60;

    // --- stats ---
    private int _framesThisSecond;
    private double _gpuAccumMs;
    private long _statT0 = Stopwatch.GetTimestamp();
    public event Action<OverlayStats>? StatsUpdated;   // ~2×/s; UI marshals to its own dispatcher

    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);

    public OverlayRenderer(FilterEngine engine, AudioAnalyzer analyzer)
    {
        _engine = engine;
        _analyzer = analyzer;
    }

    public void SetFiltersProvider(Func<IReadOnlyList<FilterSettings>> p) => _filtersProvider = p;
    public void SetTargetFps(int fps) => _targetFps = Math.Clamp(fps, 15, 240);
    public IDesktopCapture? Capture => _capture;

    /// <summary>Create device &amp; swap chain for the given Win32 hwnd sized to the monitor (physical pixels).</summary>
    public bool Initialize(IntPtr hwnd, MonitorInfo monitor)
    {
        _monitor = monitor;
        var flags = DeviceFlags.BgraSupport;
#if DEBUG
        flags |= DeviceFlags.Debug;
#endif
        Result hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
            IntPtr.Zero, DriverType.Hardware, flags,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out _device, out _, out _ctx);
        if (hr.Failure)
        {
            hr = Vortice.Direct3D11.D3D11.D3D11CreateDevice(
                IntPtr.Zero, DriverType.Hardware, DeviceFlags.BgraSupport,
                new[] { FeatureLevel.Level_11_0 }, out _device, out _, out _ctx);
            if (hr.Failure) return false;
        }

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var desc = new SwapChainDescription1
        {
            Width = (uint)monitor.Width, Height = (uint)monitor.Height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false, SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,                              // low latency
            PresentFlags = SwapChainPresentFlag.None,
            Scaling = Scaling.Stretch,                    // window is exact physical size ⇒ identity
            SwapEffect = SwapEffect.FlipDiscard,
            AlphaMode = AlphaMode.Ignore,
        };
        fixed (SwapChainDescription1* pd = &desc)
            _swap = factory.CreateSwapChainForHwnd(_device, hwnd, *pd);
        _waitable = _swap.FrameLatencyWaitableObject;     // event-driven pacing handle

        CreateRtv();
        CompileShaders();

        _capture = new DesktopDuplicationCapture(_device, monitor);
        _capture.Start();
        return true;
    }

    private void CreateRtv()
    {
        using var back = _swap!.GetBuffer<ID3D11Texture2D>(0);
        _rtv = _device.CreateRenderTargetView(back);
    }

    private const string VertexShaderSrc = @"
        struct VSOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        VSOut VSMain(uint id : SV_VertexID){
            VSOut o;
            float2 p = (id == 1) ? float2( 3, -1) : (id == 2) ? float2(-1, 3) : float2(-1,-1);
            o.pos = float4(p, 0, 1);
            o.uv  = float2(p.x * 0.5 + 0.5, 0.5 - p.y * 0.5);
            return o;
        }";

    private void CompileShaders()
    {
        // Production builds precompile with fxc and ship shaders/Filters.cso (loaded first when present).
        // The prototype compiles HLSL at runtime via d3dcompiler — zero binary blobs in the repo.
        string baseDir = Path.Combine(AppContext.BaseDirectory, "shaders");
        byte[] psIl;
        string csoPath = Path.Combine(baseDir, "Filters.cso");
        if (File.Exists(csoPath))
        {
            psIl = File.ReadAllBytes(csoPath);
        }
        else
        {
            string src = File.ReadAllText(Path.Combine(baseDir, "Filters.hlsl"));
            psIl = ShaderCompiler.CompileToBlob(src, "PS_Main", "ps_5_0")
                   ?? throw new InvalidOperationException("Failed to compile Filters.hlsl");
        }
        _ps = _device.CreatePixelShader(psIl);

        byte[] vsIl = ShaderCompiler.CompileToBlob(VertexShaderSrc, "VSMain", "vs_5_0")
                      ?? throw new InvalidOperationException("Failed to compile vertex shader");
        _vs = _device.CreateVertexShader(vsIl);

        _sampler = _device.CreateSamplerState(new SamplerDescription
        {
            Filter = FilterOption.MinLinearMagPointMipLinear,
            AddressU = TextureAddressMode.Clamp, AddressV = TextureAddressMode.Clamp,
        });

        int cbSize = ((8 + FilterRegistry.MaxActiveFilters * 4) * sizeof(float) + 15) & ~15;
        _cb = _device.CreateBuffer(new BufferDescription(cbSize, ResourceUsage.Dynamic,
            BindFlags.PixelShader, CpuAccessFlags.Write, 0));
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _loopThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Priority = ThreadPriority.Normal,       // spec: never raise priority above the game
            Name = "ARM-OverlayRender"
        };
        _loopThread.Start();
    }

    public void StopRendering()
    {
        _running = false;
        try { _loopThread?.Join(500); } catch { }
        _loopThread = null;
    }

    /// <summary>Show/hide without tearing down GPU resources (hotkey / anti-cheat kill switch).</summary>
    public void SetVisible(bool v)
    {
        _visible = v;
        if (!v) _capture?.Pause();
        else _capture?.Resume();
    }

    private void RenderLoop()
    {
        uint budgetMs = (uint)(1000 / Math.Max(1, _targetFps));
        while (_running)
        {
            // Event-driven: block until DWM can accept a frame (or timeout for adaptive skipping).
            if (_waitable != IntPtr.Zero)
                WaitForSingleObject(_waitable, budgetMs);

            if (!_running) break;
            if (!_visible || _swap == null) continue;         // hidden → idle, no GPU work at all

            var swFrame = ValueStopwatch.StartNew();

            // Adaptive capture: non-blocking acquire. If there is nothing new we still re-present
            // only when audio changed something (cheap check) — otherwise skip the whole frame.
            bool newFrame = _capture?.TryAcquireAndCopy(0) ?? false;
            var filters = _filtersProvider();
            bool anyEnabled = false;
            foreach (var f in filters) if (f.Enabled) { anyEnabled = true; break; }
            if (!newFrame && !anyEnabled) { RecordSkip(); continue; }

            Draw(filters);
            _gpuAccumMs += swFrame.GetElapsedMilliseconds();
            _framesThisSecond++;

            _swap.Present(1, PresentFlags.None);              // vsync-paced; flip-discard, 2 buffers

            // Auto-resume after secure desktop / mode change once capture reports healthy again.
            if (_capture is DesktopDuplicationCapture ddc && !ddc.IsRunning)
                ddc.Resume();

            MaybePublishStats();
        }
    }

    private void Draw(IReadOnlyList<FilterSettings> filters)
    {
        var ctx = _ctx;
        ctx.ClearRenderTargetView(_rtv!, new RawColor4(0, 0, 0, 1));
        ctx.OutputMerger.SetRenderTargets(_rtv!);
        ctx.Rasterizer.SetViewport(0, 0, (float)_monitor.Width, (float)_monitor.Height);

        var srv = _capture?.CurrentFrame;
        if (srv == null) return;                              // nothing captured yet → keep black frame

        float[] data = _engine.BuildConstantBuffer(filters, _monitor.Width, _monitor.Height, out _);
        var map = ctx.MapSubresource(_cb!, 0, MapMode.WriteDiscard, Vortice.Direct3D11.MapFlags.None);
        // map.DataPointer is void* (Vortice) — direct memcpy-style write, no marshalling allocs.
        System.Buffer.BlockCopy(data, 0, s_MapScratch ??= new byte[data.Length * 4], 0, data.Length * 4);
        Unsafe.CopyBlock(map.DataPointer.ToPointer(), Unsafe.As<byte, void>(ref s_MapScratch[0]), (uint)(data.Length * 4));
        ctx.UnmapSubresource(_cb!, 0);

        ctx.VertexShader.Set(_vs!);
        ctx.PixelShader.Set(_ps!);
        ctx.PixelShader.SetShaderResource(0, srv);
        ctx.PixelShader.SetSampler(0, _sampler!);
        ctx.PixelShader.SetConstantBuffer(0, _cb!);
        ctx.InputAssembler.PrimitiveTopology = PrimitiveTopology.TriangleList;
        ctx.Draw(3, 0);                                       // fullscreen triangle, no VB needed
    }

    private void RecordSkip() { /* skipped frames are counted as capture drops upstream */ }

    private void MaybePublishStats()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _statT0) / (double)Stopwatch.Frequency;
        if (elapsed >= 0.5)
        {
            var snap = _analyzer.Latest;
            StatsUpdated?.Invoke(new OverlayStats(
                OverlayFps: _framesThisSecond / elapsed,
                GpuMsPerFrame: _framesThisSecond > 0 ? _gpuAccumMs / _framesThisSecond : 0,
                DroppedFrames: _capture?.DroppedFrames ?? 0,
                ActiveFilters: CountEnabled(),
                AudioLevel: snap?.Rms ?? 0f,
                CaptureAlive: _capture?.IsRunning ?? false,
                Backend: _capture?.BackendName ?? "-"));
            _framesThisSecond = 0; _gpuAccumMs = 0; _statT0 = now;
        }
    }

    private int CountEnabled()
    {
        int n = 0; foreach (var f in _filtersProvider()) if (f.Enabled) n++;
        return n;
    }

    public void Dispose()
    {
        StopRendering();
        _capture?.Dispose();
        _rtv?.Dispose(); _swap?.Dispose(); _ps?.Dispose(); _vs?.Dispose();
        _cb?.Dispose(); _sampler?.Dispose();
        _ctx.Dispose(); _device.Dispose();
    }
}

/// <summary>Minimal monotonic stopwatch wrapper (no allocations per frame).</summary>
public readonly struct ValueStopwatch
{
    private readonly long _start;
    private ValueStopwatch(long s) => _start = s;
    public static ValueStopwatch StartNew() => new(Stopwatch.GetTimestamp());
    public double GetElapsedMilliseconds() => (Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency;
}
