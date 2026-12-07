using System.ComponentModel;
using System.Runtime.CompilerServices;
using ArmOverlay.Core;

namespace ArmOverlay.Rendering;

/// <summary>
/// Per-filter user settings (serialised into profiles). One instance per filter card in the UI.
/// All audio-reactivity parameters live here; the renderer converts them to GPU constants each frame.
/// </summary>
public class FilterSettings : INotifyPropertyChanged
{
    // Every setter notifies the UI and raises Changed (spectrum cards redraw). Defaults per spec:
    // all filters OFF, intensity 50%, attack 20 ms / release 180 ms.
    private bool _enabled;
    public bool Enabled { get => _enabled; set { if (_enabled != value) { _enabled = value; Notify(); } } }

    private double _intensity = 50;
    public double Intensity { get => _intensity; set { var v = Math.Clamp(value, 0, 100); if (_intensity != v) { _intensity = v; Notify(); } } }

    private double _threshold;
    public double Threshold { get => _threshold; set { var v = Math.Clamp(value, 0, 1); if (_threshold != v) { _threshold = v; Notify(); } } }

    private double _sensitivity = 1.0;
    public double Sensitivity { get => _sensitivity; set { var v = Math.Clamp(value, 0.1, 8); if (_sensitivity != v) { _sensitivity = v; Notify(); } } }

    private double _attackMs = 20;
    public double AttackMs { get => _attackMs; set { var v = Math.Clamp(value, 1, 500); if (_attackMs != v) { _attackMs = v; Notify(); } } }

    private double _releaseMs = 180;
    public double ReleaseMs { get => _releaseMs; set { var v = Math.Clamp(value, 1, 2000); if (_releaseMs != v) { _releaseMs = v; Notify(); } } }

    private double _baseValue;
    public double BaseValue { get => _baseValue; set { var v = Math.Clamp(value, -1, 1); if (_baseValue != v) { _baseValue = v; Notify(); } } }

    private BlendMode _blend = BlendMode.Lerp;
    public BlendMode Blend { get => _blend; set { if (_blend != value) { _blend = value; Notify(); } } }

    private bool _useMaxOfBands = true;
    public bool UseMaxOfBands { get => _useMaxOfBands; set { if (_useMaxOfBands != value) { _useMaxOfBands = value; Notify(); } } }

    public FilterKind Kind { get; }

    /// <summary>Bands driving this filter. Multiple bands are averaged (max-pool optional via <see cref="UseMaxOfBands"/>).</summary>
    public HashSet<AudioBand> Bands { get; } = new();

    /// <summary>Raised whenever any property changes — the UI spectrum card subscribes to redraw.</summary>
    public event Action? Changed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        Changed?.Invoke();
    }

    /// <summary>Force a change notification after bulk (profile) updates.</summary>
    public void OnExternalChanged() => Notify();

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
