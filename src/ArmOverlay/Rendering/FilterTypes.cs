using CommunityToolkit.Mvvm.ComponentModel;
using ArmOverlay.Core;

namespace ArmOverlay.Rendering;

/// <summary>
/// Per-filter user settings (serialised into profiles). One instance per filter card in the UI.
/// All audio-reactivity parameters live here; the renderer converts them to GPU constants each frame.
/// </summary>
public partial class FilterSettings : ObservableObject
{
    [ObservableProperty] private bool _enabled;                 // toggle — default OFF (spec: all off by default)
    [ObservableProperty] private double _intensity = 50;        // 0..100 %
    [ObservableProperty] private double _threshold;             // 0..1, min band energy needed to react
    [ObservableProperty] private double _sensitivity = 1.0;     // gain applied to band energy above threshold
    [ObservableProperty] private double _attackMs = 20;         // smoothing: rise time
    [ObservableProperty] private double _releaseMs = 180;       // smoothing: fall time
    [ObservableProperty] private double _baseValue;             // effect value when audio is silent (-1..1 domain)
    [ObservableProperty] private BlendMode _blend = BlendMode.Lerp;

    /// <summary>Bands driving this filter. Multiple bands are averaged (max-pool optional via <see cref="UseMaxOfBands"/>).</summary>
    public HashSet<AudioBand> Bands { get; } = new();

    [ObservableProperty] private bool _useMaxOfBands = true;

    public FilterKind Kind { get; }

    public FilterSettings(FilterKind kind)
    {
        Kind = kind;
        Bands.Add(FilterRegistry.DefaultBand(kind));
    }

    public FilterSettings Clone()
    {
        var c = new FilterSettings(Kind)
        {
            Enabled = Enabled, Intensity = Intensity, Threshold = Threshold,
            Sensitivity = Sensitivity, AttackMs = AttackMs, ReleaseMs = ReleaseMs,
            BaseValue = BaseValue, Blend = Blend, UseMaxOfBands = UseMaxOfBands
        };
        c.Bands.Clear();
        foreach (var b in Bands) c.Bands.Add(b);
        return c;
    }
}

// NOTE ON GPU LAYOUT: the renderer does not memcpy these structs. It builds a single
// float[] staging array whose element order mirrors `cbuffer PerFrame` in shaders/Filters.hlsl
// exactly (see OverlayRenderer.BuildConstantBuffer). That avoids C#/HLSL packing mismatches.

/// <summary>Per-filter values as computed each frame (settings + smoothed audio → one scalar).</summary>
public readonly struct ResolvedFilter
{
    public readonly Core.FilterKind Kind;
    public readonly Core.BlendMode Blend;
    public readonly float Amount;   // 0..1 final modulated strength
    public readonly float Base;     // static component (-1..1 typical)
    public ResolvedFilter(Core.FilterKind k, Core.BlendMode b, float amount, float @base)
    { Kind = k; Blend = b; Amount = amount; Base = @base; }
}
