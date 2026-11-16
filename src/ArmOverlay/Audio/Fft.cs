namespace ArmOverlay.Audio;

/// <summary>
/// Minimal iterative radix-2 complex FFT (float). Size must be a power of two.
/// Allocation-free per transform after construction (precomputed twiddles + bit-reversal table).
/// Chosen over third-party DSP libs to keep dependencies small; 2048-point FFT at 60 Hz is negligible CPU.
/// </summary>
public sealed class Fft
{
    public int Size { get; }
    private readonly float[] _cos, _sin;      // twiddle factors
    private readonly int[] _rev;              // bit-reversal permutation
    private readonly float[] _re, _im;        // working buffers

    public Fft(int size)
    {
        if (size < 2 || (size & (size - 1)) != 0) throw new ArgumentException("FFT size must be power of two");
        Size = size;
        _cos = new float[size / 2]; _sin = new float[size / 2];
        for (int i = 0; i < size / 2; i++)
        {
            double a = -2.0 * Math.PI * i / size;
            _cos[i] = (float)Math.Cos(a); _sin[i] = (float)Math.Sin(a);
        }
        _rev = new int[size];
        int bits = (int)Math.Log2(size);
        for (int i = 0; i < size; i++)
        {
            int r = 0;
            for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
            _rev[i] = r;
        }
        _re = new float[size]; _im = new float[size];
    }

    /// <summary>Forward transform of real input (zero-padded). Magnitudes written into <paramref name="magOut"/> (Size/2 bins).</summary>
    public void TransformReal(ReadOnlySpan<float> windowedInput, Span<float> magOut)
    {
        int n = Size;
        for (int i = 0; i < n; i++) { _re[i] = i < windowedInput.Length ? windowedInput[i] : 0f; _im[i] = 0f; }

        for (int i = 0; i < n; i++)
        {
            int j = _rev[i];
            if (j > i)
            {
                (_re[i], _re[j]) = (_re[j], _re[i]);
                (_im[i], _im[j]) = (_im[j], _im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len >> 1, step = n / len;
            for (int i = 0; i < n; i += len)
            {
                for (int k = 0; k < half; k++)
                {
                    float w = _cos[k * step], wi = _sin[k * step];
                    int a = i + k, b = a + half;
                    float tr = _re[b] * w - _im[b] * wi;
                    float ti = _re[b] * wi + _im[b] * w;
                    _re[b] = _re[a] - tr; _im[b] = _im[a] - ti;
                    _re[a] += tr;         _im[a] += ti;
                }
            }
        }

        int bins = n / 2;
        float inv = 2f / n;
        for (int i = 0; i < bins && i < magOut.Length; i++)
            magOut[i] = MathF.Sqrt(_re[i] * _re[i] + _im[i] * _im[i]) * inv;
    }
}
