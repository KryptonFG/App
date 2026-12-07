using ArmOverlay.Core;

namespace ArmOverlay.Audio;

/// <summary>Immutable snapshot of one analysis frame, consumed lock-free by the render thread.</summary>
public readonly struct SpectrumSnapshot
{
    public readonly float[] Bands;        // 7 smoothed band energies, normalised 0..1
    public readonly float[] RawBands;     // pre-smoothing (for the UI spectrum view)
    public readonly float[] Magnitudes;   // log-scaled FFT magnitudes for the visualiser
    public readonly float Rms;            // overall level 0..1
    public readonly long TimestampMs;
    public SpectrumSnapshot(float[] b, float[] raw, float[] mag, float rms, long t)
    { Bands = b; RawBands = raw; Magnitudes = mag; Rms = rms; TimestampMs = t; }
}

/// <summary>
/// Turns PCM float frames into smoothed per-band energies.
/// Pipeline: Hann window → FFT(2048) → bin integration over the 7 bands → dB-ish normalisation
/// → noise gate → attack/release one-pole smoothing (anti-flicker per spec "Не допускать дрожания").
/// Runs on the audio capture thread; publishes snapshots via an atomic reference swap.
/// </summary>
public sealed class AudioAnalyzer : IDisposable
{
    public const int FftSize = 2048;          // spec: 1024/2048 — 2048 gives ~23 Hz resolution @48k

    private readonly Fft _fft = new(FftSize);
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _mag = new float[FftSize / 2];
    private readonly float[] _ring = new float[FftSize];    // sample ring buffer
    private int _ringPos;
    private int _sampleRate = 48000;

    private readonly float[] _smoothed = new float[(int)AudioBand.Count];
    private readonly float[] _raw = new float[(int)AudioBand.Count];
    private readonly float[] _logMag = new float[96];       // UI bins (log-spaced)

    public double Sensitivity { get; set; } = 1.0;
    public double NoiseGate { get; set; } = 0.015;          // normalised energy under this reads as silence

    /// <summary>Last configured sample rate — read by the UI spectrum view for its log-frequency axis.</summary>
    public static int KnownSampleRate => _lastSr;
    private static int _lastSr = 48000;

    /// <summary>Latest snapshot. Volatile reference swap → no locks on the render path.</summary>
    public volatile SpectrumSnapshot? Latest;

    public void SetSampleRate(int sr) { if (sr != _sampleRate) { _sampleRate = sr; _lastSr = sr; } }

    /// <summary>Feed interleaved float PCM (any channel count); mono-downmixed internally.</summary>
    public void Process(ReadOnlySpan<float> samples, int channels)
    {
        for (int i = 0; i < samples.Length; i += channels)
        {
            float m = samples[i];
            for (int c = 1; c < channels; c++) m += samples[i + c];
            _ring[_ringPos] = m / Math.Max(1, channels);
            if (++_ringPos == FftSize) { _ringPos = 0; Analyze(); }
        }
    }

    private void Analyze()
    {
        // Hann window applied to the linearised ring buffer
        for (int i = 0; i < FftSize; i++)
        {
            int idx = (_ringPos + i) % FftSize;
            float w = 0.5f - 0.5f * MathF.Cos(2f * Math.PI * i / (FftSize - 1));
            _window[i] = _ring[idx] * w;
        }
        _fft.TransformReal(_window, _mag);

        float binHz = _sampleRate / (float)FftSize;
        float sum = 0;
        for (int b = 0; b < (int)AudioBand.Count; b++)
        {
            var (lo, hi) = AudioBandInfo.Ranges[b];
            int i0 = Math.Max(1, (int)(lo / binHz));
            int i1 = Math.Min(_mag.Length - 1, (int)(hi / binHz));
            float e = 0; int n = 0;
            for (int i = i0; i <= i1; i++) { e += _mag[i] * _mag[i]; n++; }
            e = n > 0 ? MathF.Sqrt(e / n) : 0f;
            // perceptual-ish compression: sqrt of magnitude, scaled by sensitivity, clamped
            float norm = Math.Clamp(MathF.Sqrt(e) * 6f * (float)Sensitivity, 0f, 1f);
            if (norm < (float)NoiseGate) norm = 0f;               // dead zone / noise threshold
            _raw[b] = norm;
            sum += norm;
        }

        long now = Environment.TickCount64;
        float dt = Math.Max(1, now - (_lastTs == 0 ? now : _lastTs)) / 1000f;
        _lastTs = now;

        // attack/release one-pole smoothing (per-band times are global defaults here;
        // per-filter smoothing happens in FilterEngine with filter-specific constants)
        for (int b = 0; b < _smoothed.Length; b++)
        {
            float target = _raw[b];
            float tau = target > _smoothed[b] ? 0.02f : 0.15f;    // 20 ms attack / 150 ms release
            float a = 1f - MathF.Exp(-dt / tau);
            _smoothed[b] += (target - _smoothed[b]) * a;
        }

        // log-spaced magnitudes for the UI visualiser
        for (int i = 0; i < _logMag.Length; i++)
        {
            float f0 = 20f * MathF.Pow(1000f, i / (float)_logMag.Length);      // 20 Hz … 20 kHz log
            int bin = Math.Min(_mag.Length - 1, (int)(f0 / binHz));
            _logMag[i] = Math.Clamp(MathF.Log10(1f + _mag[Math.Max(1, bin)] * 40f), 0f, 1f);
        }

        float rms = Math.Clamp(MathF.Sqrt(sum / _smoothed.Length), 0f, 1f);
        Latest = new SpectrumSnapshot((float[])_smoothed.Clone(), (float[])_raw.Clone(),
                                      (float[])_logMag.Clone(), rms, now);
    }

    private long _lastTs;

    public void Reset()
    {
        Array.Clear(_ring); Array.Clear(_smoothed); Array.Clear(_raw); _ringPos = 0;
        Latest = null;
    }

    public void Dispose() { }
}
