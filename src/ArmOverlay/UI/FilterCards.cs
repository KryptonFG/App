using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using ArmOverlay.Audio;
using ArmOverlay.Core;

namespace ArmOverlay.UI;

/// <summary>Filter categories shown in the left rail of the Filters tab (spec: «левая панель категорий»).</summary>
public sealed record FilterCategory(string Name, string Icon, FilterKind[] Kinds)
{
    public int Count => Kinds.Length;
}

/// <summary>
/// One card in the Filters tab. Wraps a FilterSettings and adds view-only helpers:
/// band chips (toggleable), blend-mode list, live drive value for the meter bar.
/// </summary>
public sealed class FilterCard : INotifyPropertyChanged
{
    public FilterSettings Settings { get; }
    public string Title => FilterRegistry.DisplayName(Settings.Kind);
    public string Description { get; }

    public BlendMode[] BlendModes { get; } =
        (BlendMode[])Enum.GetValues(typeof(BlendMode));

    public ObservableCollection<BandChip> BandChips { get; }

    private float _drive;
    /// <summary>Current smoothed audio-reactive drive 0..1 (pushed by the render thread via dispatcher).</summary>
    public float Drive { get => _drive; set { if (Math.Abs(_drive - value) > 0.005f) { _drive = value; OnChanged(); } } }

    public FilterCard(FilterSettings s)
    {
        Settings = s;
        Description = Descriptions.TryGetValue(s.Kind, out var d) ? d : "";
        BandChips = new ObservableCollection<BandChip>(
            Enum.GetValues<AudioBand>().Where(b => b != AudioBand.Count)
               .Select(b => new BandChip(b, s)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    private static readonly Dictionary<FilterKind, string> Descriptions = new()
    {
        [FilterKind.Brightness] = "Scales pixel luminance. Classic bass-pump look at low frequencies.",
        [FilterKind.Contrast] = "Expands/compresses luminance around mid-gray.",
        [FilterKind.Saturation] = "Colourfulness vs grayscale; vibrance-style protection of skin tones.",
        [FilterKind.HueShift] = "Rotates hue wheel — trippy on mids/highs.",
        [FilterKind.Vignette] = "Darkens screen edges; pulse with sub-bass for a 'breathing' frame.",
        [FilterKind.Temperature] = "Warm/cool white-point shift.",
        [FilterKind.Gamma] = "Mid-tone lift/gain independent of black & white points.",
        [FilterKind.Sharpen] = "Unsharp-mask style edge enhancement (neighbour taps).",
        [FilterKind.Blur] = "Soft focus / dream glow.",
        [FilterKind.Bloom] = "Bright areas bleed light (threshold + glow radius).",
        [FilterKind.ChromaticAberration] = "RGB channel offset — great on transients.",
        [FilterKind.FilmGrain] = "Animated noise grain.",
        [FilterKind.Scanlines] = "CRT horizontal lines.",
        [FilterKind.Posterize] = "Quantises levels — retro banding.",
        [FilterKind.NightMode] = "Blue-light cut for late sessions.",
        [FilterKind.Colorblind] = "Deuteranopia/protanopia assist boost.",
        [FilterKind.EdgeDetect] = "Sobel outline emphasis.",
        [FilterKind.Pixelate] = "Mosaic blocks.",
        [FilterKind.WaveDistortion] = "Sine warp of UV coordinates.",
    };
}

/// <summary>Chip binding one AudioBand to the filter's Bands set.</summary>
public sealed class BandChip : INotifyPropertyChanged
{
    private readonly FilterSettings _s;
    public AudioBand Band { get; }
    public string Label => AudioBandInfo.Names[(int)Band];
    public bool Active
    {
        get => _s.Bands.Contains(Band);
        set { if (value && !_s.Bands.Contains(Band)) _s.Bands.Add(Band);
              else if (!value && _s.Bands.Count > 1) _s.Bands.Remove(Band);
              OnChanged(); }
    }
    public BandChip(AudioBand b, FilterSettings s) { Band = b; _s = s; }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

/// <summary>Simple ICommand relay used across the panel.</summary>
public sealed class RelayCommand : ICommand
{
    private readonly Action<object?> _exec;
    private readonly Func<object?, bool>? _can;
    public RelayCommand(Action<object?> exec, Func<object?, bool>? can = null) { _exec = exec; _can = can; }
    public RelayCommand(Action exec) { _exec = _ => exec(); }
    public bool CanExecute(object? p) => _can?.Invoke(p) ?? true;
    public void Execute(object? p) => _exec(p);
    public event EventHandler? CanExecuteChanged
    {
        add { } remove { }   // commands here are always enabled except where IsEnabled binds
    }
}
