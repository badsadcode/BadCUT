using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadCut.App.Services;
using BadCut.Core.Scopes;

namespace BadCut.App.Controls;

/// <summary>
/// Video scopes for the picture the preview shows (the GPU frame, which is the export's picture): waveform, RGB parade,
/// vectorscope and histogram, any of them at once. Work happens only while the panel is visible (as a tab or in its
/// own window), always on the newest frame: a slow scope skips frames, it never queues them.
/// </summary>
public sealed class ScopesPanel : DockPanel
{
    public enum Kind { Waveform, Parade, Vectorscope, Histogram }

    private readonly AppSettings _settings;
    private readonly UniformGrid _grid = new() { Margin = new Thickness(6, 0, 6, 6) };
    private readonly WrapPanel _toggles = new() { Margin = new Thickness(8, 6, 8, 4) };
    private readonly TextBlock _note = new() { FontSize = 11, Margin = new Thickness(10, 0, 10, 6), TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<Kind, ScopeView> _views = [];
    private BitmapSource? _last, _pending;
    private bool _busy;

    public ScopesPanel(AppSettings settings)
    {
        _settings = settings;
        if (_settings.ScopesShown.Count == 0) _settings.ScopesShown = [nameof(Kind.Waveform), nameof(Kind.Vectorscope)];
        foreach (var kind in Enum.GetValues<Kind>())
        {
            var k = kind;
            _views[k] = new ScopeView(k);
            var t = new ToggleButton
            {
                Content = k == Kind.Parade ? "RGB Parade" : k.ToString(), IsChecked = _settings.ScopesShown.Contains(k.ToString()),
                Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 2, 8, 2), ToolTip = Help(k),
            };
            t.Click += (_, _) =>
            {
                if (t.IsChecked == true) { if (!_settings.ScopesShown.Contains(k.ToString())) _settings.ScopesShown.Add(k.ToString()); }
                else _settings.ScopesShown.Remove(k.ToString());
                _settings.Save();
                Layout();
            };
            _toggles.Children.Add(t);
        }
        SetDock(_toggles, Dock.Top);
        SetDock(_note, Dock.Bottom);
        Children.Add(_toggles);
        Children.Add(_note);
        Children.Add(_grid);
        _note.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        _note.Text = "Measures the picture in the preview (at its preview quality), the same picture the export makes.";
        Layout();
        IsVisibleChanged += (_, _) => { if (IsVisible && _last != null) Feed(_last); };
    }

    private static string Help(Kind k) => k switch
    {
        Kind.Waveform => "Brightness across the picture: left to right as in the frame, bottom = black (0 %), top = white (100 %).",
        Kind.Parade => "Red, green and blue waveforms side by side: equal heights on something white or grey = no colour cast.",
        Kind.Vectorscope => "Colour: direction = hue, distance from the centre = saturation. The boxes are 75 % colour bars; the line is where skin tones sit.",
        _ => "How many pixels sit at each level, for red, green, blue and brightness. Piled up at an edge = clipped.",
    };

    private void Layout()
    {
        foreach (var frame in _grid.Children.OfType<Border>()) frame.Child = null;      // a scope can only sit in one frame
        _grid.Children.Clear();
        var shown = Enum.GetValues<Kind>().Where(k => _settings.ScopesShown.Contains(k.ToString())).ToList();
        _grid.Columns = shown.Count <= 1 ? 1 : 2;
        foreach (var k in shown) _grid.Children.Add(new Border { Child = _views[k], Margin = new Thickness(3), CornerRadius = new CornerRadius(4), ClipToBounds = true });
        if (shown.Count == 0) _grid.Children.Add(new TextBlock { Text = "Pick a scope above.", Margin = new Thickness(8) });
        if (_last != null) Feed(_last);
    }

    /// <summary>A new preview frame. Cheap when the panel isn't showing (it only remembers the frame).</summary>
    public void Feed(BitmapSource? frame)
    {
        if (frame == null) return;
        _last = frame;
        if (!IsVisible || _settings.ScopesShown.Count == 0) return;
        _pending = frame;
        if (!_busy) Pump();
    }

    private async void Pump()
    {
        _busy = true;
        try
        {
            while (_pending is { } frame)
            {
                _pending = null;
                BitmapSource src = frame.Format == PixelFormats.Bgra32 || frame.Format == PixelFormats.Pbgra32
                    ? frame : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int w = src.PixelWidth, h = src.PixelHeight;
                if (w <= 0 || h <= 0) continue;
                var px = new byte[w * h * 4];
                src.CopyPixels(px, w * 4, 0);
                var a = await Task.Run(() => ScopeAnalysis.Analyze(px, w, h, w * 4));
                foreach (var v in _views.Values) if (v.Parent != null) v.Update(a);
            }
        }
        catch (Exception ex) { App.Log("SCOPES", ex.Message); }
        finally { _busy = false; }
    }

    // ------------------------------------------------------------------ one scope

    private sealed class ScopeView : FrameworkElement
    {
        private readonly Kind _kind;
        private WriteableBitmap? _image;
        private ScopeAnalysis? _data;
        private static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromRgb(0x0E, 0x0E, 0x13)));
        private static readonly Pen Grid = FrozenPen(Color.FromArgb(70, 200, 200, 220), 1);
        private static readonly Pen GridStrong = FrozenPen(Color.FromArgb(120, 200, 200, 220), 1);
        private static readonly Typeface Face = new("Segoe UI");

        public ScopeView(Kind kind) { _kind = kind; MinHeight = 150; ToolTip = Help(kind); }

        private static Brush Frozen(Brush b) { b.Freeze(); return b; }
        private static Pen FrozenPen(Color c, double w) { var p = new Pen(new SolidColorBrush(c), w); p.Freeze(); return p; }

        public void Update(ScopeAnalysis a)
        {
            _data = a;
            if (_kind != Kind.Histogram) _image = Paint(a);
            InvalidateVisual();
        }

        /// <summary>Counts → brightness: logarithmic, so both a few pixels and a big flat area stay readable.</summary>
        private static double Level(int count, double typical) => count == 0 ? 0 : Math.Min(1, 0.18 + 0.82 * Math.Log(1 + count) / Math.Log(1 + typical));

        private WriteableBitmap Paint(ScopeAnalysis a)
        {
            const int L = ScopeAnalysis.Levels;
            int cols = a.Columns;
            if (_kind == Kind.Vectorscope)
            {
                var px = new byte[L * L * 4];
                double typical = Math.Max(4, a.Samples / 600.0);
                for (int v = 0; v < L; v++)
                    for (int u = 0; u < L; u++)
                    {
                        int n = a.Vector[v * L + u];
                        if (n == 0) continue;
                        double t = Level(n, typical);
                        // The colour that lives there (at mid brightness), brightened by how many pixels have it.
                        double cb = (u - 128) / 127.5, cr = (v - 128) / 127.5;
                        double r = 0.55 + 1.5748 * cr * 0.5, b = 0.55 + 1.8556 * cb * 0.5, g = (0.55 - 0.2126 * r - 0.0722 * b) / 0.7152;
                        int o = ((L - 1 - v) * L + u) * 4;                                 // Cr up
                        px[o + 2] = (byte)(255 * Math.Clamp(0.35 + 0.65 * r, 0, 1) * t);
                        px[o + 1] = (byte)(255 * Math.Clamp(0.35 + 0.65 * g, 0, 1) * t);
                        px[o] = (byte)(255 * Math.Clamp(0.35 + 0.65 * b, 0, 1) * t);
                        px[o + 3] = 255;
                    }
                return Bitmap(L, L, px);
            }
            int channels = _kind == Kind.Parade ? 3 : 1;
            int width = cols * channels;
            var img = new byte[width * L * 4];
            double typ = Math.Max(2, a.Samples / (double)cols / 40);
            (double R, double G, double B)[] tints = _kind == Kind.Parade ? [(1, 0.32, 0.32), (0.35, 1, 0.45), (0.4, 0.55, 1)] : [(0.62, 1, 0.72)];
            for (int c = 0; c < channels; c++)
                for (int x = 0; x < cols; x++)
                    for (int level = 0; level < L; level++)
                    {
                        int n = _kind == Kind.Parade ? a.Parade[(c * cols + x) * L + level] : a.Waveform[x * L + level];
                        if (n == 0) continue;
                        double t = Level(n, typ);
                        int o = ((L - 1 - level) * width + c * cols + x) * 4;
                        img[o + 2] = (byte)(255 * tints[c].R * t); img[o + 1] = (byte)(255 * tints[c].G * t); img[o] = (byte)(255 * tints[c].B * t); img[o + 3] = 255;
                    }
            return Bitmap(width, L, img);
        }

        private WriteableBitmap Bitmap(int w, int h, byte[] px)
        {
            var bmp = _image is { } old && old.PixelWidth == w && old.PixelHeight == h ? old : new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            bmp.WritePixels(new Int32Rect(0, 0, w, h), px, w * 4, 0);
            return bmp;
        }

        private void Label(DrawingContext dc, string text, Point at, double size = 9.5, Brush? brush = null) =>
            dc.DrawText(new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, brush ?? Grid.Brush, VisualTreeHelper.GetDpi(this).PixelsPerDip), at);

        protected override void OnRender(DrawingContext dc)
        {
            double W = ActualWidth, H = ActualHeight;
            dc.DrawRectangle(Back, null, new Rect(0, 0, W, H));
            string title = _kind == Kind.Parade ? "RGB Parade" : _kind.ToString();
            if (_kind == Kind.Vectorscope) RenderVector(dc, W, H);
            else if (_kind == Kind.Histogram) RenderHistogram(dc, W, H);
            else RenderWave(dc, W, H);
            Label(dc, title, new Point(6, 3), 10.5, Brushes.Gray);
            if (_data == null) Label(dc, "waiting for a frame…", new Point(6, H - 16));
        }

        private void RenderWave(DrawingContext dc, double W, double H)
        {
            var area = new Rect(28, 16, Math.Max(1, W - 34), Math.Max(1, H - 22));
            if (_image != null) dc.DrawImage(_image, area);
            foreach (var pct in new[] { 0, 25, 50, 75, 100 })
            {
                double y = area.Bottom - area.Height * pct / 100.0;
                dc.DrawLine(pct is 0 or 100 ? GridStrong : Grid, new Point(area.Left, y), new Point(area.Right, y));
                Label(dc, pct.ToString(), new Point(2, y - 7));
            }
            if (_kind == Kind.Parade)
                for (int i = 1; i < 3; i++)
                {
                    double x = area.Left + area.Width * i / 3;
                    dc.DrawLine(GridStrong, new Point(x, area.Top), new Point(x, area.Bottom));
                }
        }

        private void RenderVector(DrawingContext dc, double W, double H)
        {
            double size = Math.Max(10, Math.Min(W, H - 14) - 8);
            var area = new Rect((W - size) / 2, 14 + (H - 14 - size) / 2, size, size);
            var c = new Point(area.Left + size / 2, area.Top + size / 2);
            double R = size / 2;
            dc.DrawEllipse(null, GridStrong, c, R, R);
            dc.DrawEllipse(null, Grid, c, R * 0.75, R * 0.75);
            dc.DrawLine(Grid, new Point(c.X - R, c.Y), new Point(c.X + R, c.Y));
            dc.DrawLine(Grid, new Point(c.X, c.Y - R), new Point(c.X, c.Y + R));
            if (_image != null) dc.DrawImage(_image, area);
            // Skin-tone line (the "I" line, 123°).
            double a = 123 * Math.PI / 180;
            dc.DrawLine(FrozenPen(Color.FromArgb(150, 255, 190, 140), 1), c, new Point(c.X + Math.Cos(a) * R, c.Y - Math.Sin(a) * R));
            // 75 % colour-bar targets.
            foreach (var (name, r, g, b) in new[] { ("R", 191, 0, 0), ("Mg", 191, 0, 191), ("B", 0, 0, 191), ("Cy", 0, 191, 191), ("G", 0, 191, 0), ("Yl", 191, 191, 0) })
            {
                var (cb, cr) = ScopeAnalysis.Chroma(r, g, b);
                var p = new Point(c.X + cb / 127.5 * R, c.Y - cr / 127.5 * R);
                dc.DrawRectangle(null, GridStrong, new Rect(p.X - 5, p.Y - 5, 10, 10));
                Label(dc, name, new Point(p.X + 6, p.Y - 6));
            }
        }

        private void RenderHistogram(DrawingContext dc, double W, double H)
        {
            var area = new Rect(6, 18, Math.Max(1, W - 12), Math.Max(1, H - 24));
            foreach (var pct in new[] { 25, 50, 75 })
            {
                double x = area.Left + area.Width * pct / 100.0;
                dc.DrawLine(Grid, new Point(x, area.Top), new Point(x, area.Bottom));
            }
            if (_data is not { } a) return;
            const int L = ScopeAnalysis.Levels;
            // Scale to the busiest level that isn't pure black or white (those spike and would flatten the rest).
            int max = 1;
            for (int ch = 0; ch < 4; ch++) for (int i = 1; i < L - 1; i++) max = Math.Max(max, a.Histogram[ch * L + i]);
            Geometry Curve(int ch, bool closed)
            {
                var g = new StreamGeometry();
                using (var ctx = g.Open())
                {
                    ctx.BeginFigure(new Point(area.Left, area.Bottom), closed, closed);
                    for (int i = 0; i < L; i++)
                    {
                        double v = Math.Min(1, a.Histogram[ch * L + i] / (double)max);
                        ctx.LineTo(new Point(area.Left + area.Width * i / (L - 1), area.Bottom - area.Height * v), true, false);
                    }
                    ctx.LineTo(new Point(area.Right, area.Bottom), true, false);
                }
                g.Freeze();
                return g;
            }
            Color[] colours = [Color.FromArgb(90, 255, 70, 70), Color.FromArgb(90, 70, 230, 100), Color.FromArgb(90, 80, 130, 255)];
            for (int ch = 0; ch < 3; ch++) dc.DrawGeometry(new SolidColorBrush(colours[ch]), null, Curve(ch, true));
            dc.DrawGeometry(null, FrozenPen(Color.FromArgb(220, 235, 235, 240), 1.2), Curve(3, false));
        }
    }
}
