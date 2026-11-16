namespace ArmOverlay.Core;

/// <summary>Audio frequency bands used for filter modulation (spec section "Аудио-анализ").</summary>
public enum AudioBand
{
    SubBass = 0,   // 20–60 Hz
    Bass,          // 60–250
    LowMid,        // 250–500
    Mid,           // 500–2k
    HighMid,       // 2k–4k
    Presence,      // 4k–6k
    Brilliance,    // 6k–20k
    Count
}

public static class AudioBandInfo
{
    public static readonly (float Lo, float Hi)[] Ranges =
    {
        (20f, 60f), (60f, 250f), (250f, 500f), (500f, 2000f),
        (2000f, 4000f), (4000f, 6000f), (6000f, 20000f),
    };

    public static readonly string[] Names =
    {
        "Sub-bass", "Bass", "Low-mid", "Mid", "High-mid", "Presence", "Brilliance"
    };

    public static string Label(AudioBand b) => $"{Names[(int)b]} ({Ranges[(int)b].Lo:0}–{Ranges[(int)b].Hi:0} Hz)";
}

/// <summary>Blend modes available when a filter mixes its result with the incoming pixel.</summary>
public enum BlendMode { Lerp = 0, Add, Multiply, Screen, Overlay }

/// <summary>Filter identifiers. MVP ships the first five; the rest are pipeline-complete extensions.</summary>
public enum FilterKind
{
    Brightness = 0,   // MVP
    Contrast,         // MVP
    Saturation,       // MVP
    HueShift,         // MVP
    Vignette,         // MVP
    Temperature,
    Gamma,
    Sharpen,
    Blur,
    Bloom,
    ChromaticAberration,
    FilmGrain,
    Scanlines,
    Posterize,
    NightMode,
    Colorblind,
    EdgeDetect,
    Pixelate,
    WaveDistortion,
    KindCount
}

public static class FilterRegistry
{
    /// <summary>Shader register slot (cbuffer t-slot index in the PS constant buffer array) per kind.</summary>
    public const int MaxActiveFilters = 16;

    public static readonly FilterKind[] MvpDefaults =
    {
        FilterKind.Brightness, FilterKind.Contrast, FilterKind.Saturation,
        FilterKind.HueShift, FilterKind.Vignette
    };

    public static string DisplayName(FilterKind k) => k switch
    {
        FilterKind.Brightness => "Brightness",
        FilterKind.Contrast => "Contrast",
        FilterKind.Saturation => "Saturation / Vibrance",
        FilterKind.HueShift => "Hue shift",
        FilterKind.Vignette => "Vignette",
        FilterKind.Temperature => "Color tint / temperature",
        FilterKind.Gamma => "Gamma",
        FilterKind.Sharpen => "Sharpening",
        FilterKind.Blur => "Blur",
        FilterKind.Bloom => "Bloom / Glow",
        FilterKind.ChromaticAberration => "Chromatic aberration",
        FilterKind.FilmGrain => "Film grain",
        FilterKind.Scanlines => "Scanlines",
        FilterKind.Posterize => "Posterize",
        FilterKind.NightMode => "Night mode (blue-light)",
        FilterKind.Colorblind => "Colorblind assist",
        FilterKind.EdgeDetect => "Edge detection",
        FilterKind.Pixelate => "Pixelate / mosaic",
        FilterKind.WaveDistortion => "Wave distortion",
        _ => k.ToString(),
    };

    /// <summary>Default audio band a filter maps to when the user adds it.</summary>
    public static AudioBand DefaultBand(FilterKind k) => k switch
    {
        FilterKind.Brightness or FilterKind.Vignette or FilterKind.WaveDistortion or FilterKind.Pixelate => AudioBand.Bass,
        FilterKind.HueShift or FilterKind.ChromaticAberration or FilterKind.FilmGrain => AudioBand.Brilliance,
        FilterKind.Sharpen or FilterKind.EdgeDetect or FilterKind.Scanlines => AudioBand.Presence,
        FilterKind.Bloom => AudioBand.HighMid,
        _ => AudioBand.Mid,
    };

    /// <summary>Filters that need neighbouring texels (tap offsets must be scaled by resolution).</summary>
    public static bool IsNeighborhoodOp(FilterKind k) =>
        k is FilterKind.Sharpen or FilterKind.Blur or FilterKind.Bloom
          or FilterKind.EdgeDetect or FilterKind.WaveDistortion;
}
