using ArmOverlay.Audio;
using ArmOverlay.Core;
using ArmOverlay.Rendering;

namespace ArmOverlay.Filters;

/// <summary>
/// CPU-side audio→parameter engine. Runs once per rendered frame on the render thread:
/// reads the latest SpectrumSnapshot, applies per-filter threshold/sensitivity/attack/release
/// and produces the ResolvedFilter list + constant-buffer float array for the GPU.
/// Formula (spec): value = base + intensity * f(bandEnergy, threshold, sensitivity, smoothing)
/// </summary>
public sealed class FilterEngine
{
    private readonly AudioAnalyzer _analyzer;
    private readonly Dictionary<FilterKind, float> _smoothed = new();  // per-filter smoothed drive 0..1
    private long _lastTickMs;

    /// <summary>Master mix exposed to UI.</summary>
    public double GlobalIntensity { get; set; } = 1.0;
    public bool HudEnabled { get; set; }

    public FilterEngine(AudioAnalyzer analyzer) => _analyzer = analyzer;

    /// <summary>Builds the flat float[] matching `cbuffer PerFrame` in Filters.hlsl.</summary>
    /// Layout: 8 header floats, then MAX_FILTERS × 4 floats (kind, blend, amount, base — as floats).
    public float[] BuildConstantBuffer(IReadOnlyList<FilterSettings> filters, int texW, int texH, out FrameStats stats)
    {
        const int MaxF = FilterRegistry.MaxActiveFilters;
        var buf = new float[8 + MaxF * 4];
        var snap = _analyzer.Latest;
        long now = Environment.TickCount64;
        float dt = _lastTickMs == 0 ? 1f / 60f : Math.Clamp((now - _lastTickMs) / 1000f, 0.001f, 0.25f);
        _lastTickMs = now;

        int active = 0;
        float level = snap?.Rms ?? 0f;
        for (int i = 0; i < filters.Count && active < MaxF; i++)
        {
            var fs = filters[i];
            if (!fs.Enabled) continue;

            // --- band selection (average or max of chosen bands) ---
            float energy = 0; int nb = 0;
            if (snap != null)
                foreach (var b in fs.Bands)
                {
                    float e = snap.Value.Bands[(int)b];
                    if (fs.UseMaxOfBands) energy = Math.Max(energy, e); else energy += e;
                    nb++;
                }
            if (!fs.UseMaxOfBands && nb > 1) energy /= nb;

            // --- threshold + sensitivity with soft knee (no flicker at the gate edge) ---
            float t = (float)fs.Threshold;
            float knee = Math.Min(0.05f, t * 0.5f);
            float gated = Math.Clamp((energy - t + knee) / (knee * 2 + 1e-5f), 0f, 1f) * energy * (float)fs.Sensitivity;
            gated = Math.Clamp(gated, 0f, 1f);

            // --- per-filter attack/release one-pole smoothing ---
            float tau = gated > (_smoothed.TryGetValue(fs.Kind, out float prev) ? prev : 0f)
                        ? (float)(fs.AttackMs / 1000.0) : (float)(fs.ReleaseMs / 1000.0);
            float aCoef = 1f - MathF.Exp(-dt / Math.Max(0.001f, tau));
            float sm = (_smoothed.TryGetValue(fs.Kind, out float p2) ? p2 : 0f) + (gated - (p2)) * aCoef;
            _smoothed[fs.Kind] = sm;

            int slot = active * 4 + 8;
            buf[slot + 0] = (float)(int)fs.Kind;                       // reinterpreted as int in HLSL
            buf[slot + 1] = (float)(int)fs.Blend;
            // intensity slider scales the audio drive; baseValue adds a static offset (spec formula:
            // value = base + intensity * f(band)) — the shader applies both via amount & baseValue.
            buf[slot + 2] = Math.Clamp(sm * (float)(fs.Intensity / 100.0), 0f, 1f);
            buf[slot + 3] = (float)fs.BaseValue;
            active++;
        }

        buf[0] = (float)GlobalIntensity;
        buf[1] = texH > 0 ? texW / (float)texH : 1.77f;
        buf[2] = 1f / Math.Max(1, texW);
        buf[3] = 1f / Math.Max(1, texH);
        buf[4] = now / 1000f;
        buf[5] = level;
        buf[6] = active;
        buf[7] = (HudEnabled ? 2u : 0u) | ((snap != null && now - snap.Value.TimestampMs < 500) ? 1u : 0u);

        stats = new FrameStats(active, level);
        return buf;
    }

    /// <summary>Reset all per-filter smoothers (profile switch / overlay restart).</summary>
    public void Reset() => _smoothed.Clear();
}

public readonly record struct FrameStats(int ActiveFilters, float AudioLevel);
