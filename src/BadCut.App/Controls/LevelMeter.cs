using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace BadCut.App.Controls;

/// <summary>
/// A stereo level meter: for each side, a bar to the peak (bright) over the RMS (solid), a peak-hold tick, and a clip
/// light at the top that stays red once anything reached 0 dBFS (click it to reset). Scale −60 … 0 dBFS.
/// Ballistics like a desk meter: rises at once, falls at 20 dB/s; the hold tick stays 1.5 s.
/// </summary>
public sealed class LevelMeter : FrameworkElement
{
    private const double Floor = -60, FallDbPerSecond = 20, HoldSeconds = 1.5;
    private readonly double[] _peak = [Floor, Floor], _rms = [Floor, Floor], _hold = [Floor, Floor], _holdAge = [0, 0];
    private bool _clipped;
    private readonly bool _scale;

    private static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x18)));
    private static readonly Brush Bar = Frozen(new LinearGradientBrush(new GradientStopCollection
    {
        new(Color.FromRgb(0xFF, 0x4A, 0x55), 0.0), new(Color.FromRgb(0xFF, 0xB0, 0x4C), 0.1), new(Color.FromRgb(0xF2, 0xE0, 0x5A), 0.2),
        new(Color.FromRgb(0x4C, 0xD9, 0x7B), 0.35), new(Color.FromRgb(0x2F, 0xB3, 0x6D), 1.0),
    }, new Point(0, 0), new Point(0, 1)));
    private static readonly Brush Tick = Frozen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)));
    private static readonly Pen ScalePen = FrozenPen(Color.FromArgb(60, 220, 220, 235));

    /// <param name="scale">Draw dB labels (the master's meter).</param>
    public LevelMeter(bool scale = false)
    {
        _scale = scale;
        Width = scale ? 46 : 20;
        Cursor = Cursors.Hand;
        ToolTip = "Level: bright bar = peak, solid = average (RMS), tick = recent peak. Red light = clipped (reached 0 dBFS): click to reset.";
        MouseLeftButtonDown += (_, _) => { _clipped = false; InvalidateVisual(); };
    }

    private static Brush Frozen(Brush b) { b.Freeze(); return b; }
    private static Pen FrozenPen(Color c) { var p = new Pen(new SolidColorBrush(c), 1); p.Freeze(); return p; }

    private static double Db(double linear) => linear <= 1e-6 ? Floor : Math.Max(Floor, 20 * Math.Log10(linear));

    /// <summary>New levels (linear, 1 = 0 dBFS) after <paramref name="seconds"/>. Returns false once fully at rest.</summary>
    public bool Push(double peakL, double peakR, double rmsL, double rmsR, double seconds)
    {
        double fall = FallDbPerSecond * seconds;
        double[] p = [Db(peakL), Db(peakR)], r = [Db(rmsL), Db(rmsR)];
        bool moving = false;
        for (int ch = 0; ch < 2; ch++)
        {
            _peak[ch] = Math.Max(p[ch], _peak[ch] - fall);
            _rms[ch] = Math.Max(r[ch], _rms[ch] - fall);
            if (_peak[ch] >= _hold[ch]) { _hold[ch] = _peak[ch]; _holdAge[ch] = 0; }
            else if ((_holdAge[ch] += seconds) > HoldSeconds) _hold[ch] = Math.Max(_peak[ch], _hold[ch] - fall * 2);
            moving |= _peak[ch] > Floor || _hold[ch] > Floor;
        }
        if (peakL >= 0.9999 || peakR >= 0.9999) _clipped = true;
        InvalidateVisual();
        return moving;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double W = ActualWidth, H = ActualHeight;
        const double light = 6, gap = 3;
        double top = light + gap, height = Math.Max(1, H - top);
        double barsLeft = _scale ? 22 : 0, barsWidth = W - barsLeft, bw = (barsWidth - 2) / 2;
        double Y(double db) => top + height * (Math.Max(Floor, Math.Min(0, db)) / Floor);

        dc.DrawRectangle(_clipped ? Brushes.Red : new SolidColorBrush(Color.FromRgb(0x3A, 0x1A, 0x1E)), null, new Rect(barsLeft, 0, barsWidth, light));
        if (_scale)
        {
            var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            foreach (var db in new[] { 0, -6, -12, -18, -24, -36, -48 })
            {
                double y = Y(db);
                dc.DrawLine(ScalePen, new Point(barsLeft - 3, y), new Point(W, y));
                var t = new FormattedText(db.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 8.5, ScalePen.Brush, dpi);
                dc.DrawText(t, new Point(barsLeft - 4 - t.Width, y - t.Height / 2));
            }
        }
        for (int ch = 0; ch < 2; ch++)
        {
            double x = barsLeft + ch * (bw + 2);
            var area = new Rect(x, top, bw, height);
            dc.DrawRectangle(Back, null, area);
            // Peak: the gradient, dimmed; RMS: the gradient at full strength below it.
            dc.PushClip(new RectangleGeometry(new Rect(x, Y(_peak[ch]), bw, area.Bottom - Y(_peak[ch]))));
            dc.PushOpacity(0.45);
            dc.DrawRectangle(Bar, null, area);
            dc.Pop();
            dc.Pop();
            dc.PushClip(new RectangleGeometry(new Rect(x, Y(_rms[ch]), bw, area.Bottom - Y(_rms[ch]))));
            dc.DrawRectangle(Bar, null, area);
            dc.Pop();
            if (_hold[ch] > Floor + 0.5) dc.DrawRectangle(Tick, null, new Rect(x, Y(_hold[ch]) - 1, bw, 2));
        }
    }
}
