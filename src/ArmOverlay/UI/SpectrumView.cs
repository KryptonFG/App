using System.Windows;
using System.Windows.Media;
using ArmOverlay.Audio;

namespace ArmOverlay.UI;

/// <summary>
/// Lightweight WPF control that draws the live FFT spectrum + band overlays.
/// Bind <see cref="SnapshotSource"/> to AppViewModel.CurrentSpectrum (updated ~60 Hz via the
/// analyzer's Latest property); the control repaints on a DispatcherTimer at 30 Hz — half rate
/// is plenty for a visualiser and keeps UI CPU cost negligible next to the GPU pipeline.
/// Rendering uses DrawingContext primitives (no per-pixel bitmaps).
/// </summary>
public sealed class SpectrumView : FrameworkElement
{
    private readonly Pen _bandPen;
    private readonly Pen _gridPen;
    private DispatcherTimer? _timer;
    private SpectrumSnapshot? _last;

    /// <summary>Set from the view-model to () => ViewModel.CurrentSpectrum.</summary>
    public Func<SpectrumSnapshot?>? SnapshotProvider { get; set; }

    static SpectrumView()
    {
        DefaultStyleKeyProperty.OverrideMetadata(typeof(SpectrumView),
            new FrameworkPropertyMetadata(typeof(SpectrumView)));
    }

    public SpectrumView()
    {
        _bandPen = new Pen(new SolidColorBrush(Color.FromRgb(0x76, 0xB9, 0x00)), 1.5);
        _gridPen = new Pen(new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), 0.5);
        _freezable(_bandPen); _freezable(_gridPen);

        // FrameworkElement has no template pipeline of its own — start pumping on load instead
        // of OnApplyTemplate (which never fires for a bare FrameworkElement).
        Loaded += (_, _) =>
        {
            _timer ??= new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)   // 30 Hz repaint cap
            };
            _timer.Tick += (_, _) => { _last = SnapshotProvider?.Invoke(); InvalidateVisual(); };
            _timer.Start();
        };
        IsVisibleChanged += (_, e) =>
        {
            if (_timer == null) return;
            if ((bool)e.NewValue) _timer.Start(); else _timer.Stop();
        };
    }

    private static void _freezable(Freeze f) { if (f.CanFreeze) f.Freeze(); }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth; var h = ActualHeight;
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x14)), null, new Rect(0, 0, w, h));

        var snap = _last;
        if (snap == null || snap.Value.Magnitudes == null)
        {
            var ft = new FormattedText("no audio yet", CultureInfo_Invariant, 1.0,
                new Typeface("Segoe UI"), 12, Brushes.Gray, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
            return;
        }

        // horizontal gridlines at -12/-6/0 dB-ish positions
        for (int i = 1; i <= 3; i++)
        {
            double y = h * i / 4.0;
            dc.DrawLine(_gridPen, new Point(0, y), new Point(w, y));
        }

        // log-frequency axis: map magnitude bins (linear freq) onto log x for an EQ-like look
        var mags = snap.Value.Magnitudes;
        int n = mags.Length;
        const float fMin = 20f, fMax = 20000f;
        // Magnitudes cover FftSize/2 bins across sampleRate/2 Hz (48 kHz assumed when unknown).
        double binHz = (AudioAnalyzer.KnownSampleRate > 0 ? AudioAnalyzer.KnownSampleRate : 48000) / (double)(n * 2);

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            bool first = true;
            // walk log decades across width
            const int steps = 220;
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                float hz = fMin * MathF.Pow(fMax / fMin, (float)t);
                int bin = (int)(hz / Math.Max(1f, (float)binHz));
                float mag = bin >= 0 && bin < n ? mags[bin] : 0f;
                // simple peak-hold between neighbour bins to avoid gaps at low frequencies
                for (int k = 1; k <= 2 && bin + k < n; k++) mag = Math.Max(mag, mags[bin + k]);
                var pt = new Point(t * w, h - Math.Clamp(mag, 0f, 1f) * h);
                if (first) { g.BeginFigure(pt, false, false); first = false; }
                else g.LineTo(pt, true, true);
            }
        }
        geo.Freeze();
        dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(0x50, 0x76, 0xB9, 0x00)), _bandPen, geo);

        // vertical band-boundary markers with labels
        var ranges = Core.AudioBandInfo.Ranges;
        var tf = new Typeface("Segoe UI");
        for (int b = 0; b < ranges.Length; b++)
        {
            double xLo = Math.Log(ranges[b].Lo / fMin) / Math.Log(fMax / fMin) * w;
            double xHi = Math.Log(ranges[b].Hi / fMin) / Math.Log(fMax / fMin) * w;
            float lvl = snap.Value.Bands[b];
            var fill = new SolidColorBrush(Color.FromArgb((byte)(30 + lvl * 90), 0x76, 0xB9, 0x00));
            dc.DrawRectangle(fill, null, new Rect(xLo, 0, Math.Max(1, xHi - xLo), h));
            var label = new FormattedText(Core.AudioBandInfo.Names[b], CultureInfo_Invariant, 1.0, tf, 8.5,
                Brushes.AntiqueWhite, VisualTreeHelper.GetDpi(this).PixelsPerDip)
            { MaxTextWidth = Math.Max(20, xHi - xLo - 2), Trimming = TextTrimming.CharacterEllipsis };
            dc.DrawText(label, new Point(xLo + 2, h - label.Height - 2));
        }
    }

    private static readonly System.Globalization.CultureInfo CultureInfo_Invariant =
        System.Globalization.CultureInfo.InvariantCulture;
}
