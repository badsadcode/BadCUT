using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using BadCut.Core.Model;

namespace BadCut.Text;

/// <summary>
/// Titles drawn by Windows' own text engine (WPF): any installed font, italic, alignment, letter and line spacing,
/// gradient fill, outline, soft shadow, glow and rounded boxes, none of which FFmpeg's drawtext can do. The same picture
/// feeds the GPU preview and the export, so they agree.
///
/// Layers, back to front: box, shadow (offset, optionally blurred), glow (blurred), outline, fill. Text is turned into
/// geometry first, so the outline is a true stroke around each letter. WPF must draw on an STA thread: every request
/// runs on one dedicated thread here, so callers can be anywhere (the GPU render thread, the exporter).
/// </summary>
public sealed class WpfTitleRasterizer : ITitleRasterizer, IDisposable
{
    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;

    public WpfTitleRasterizer()
    {
        _thread = new Thread(() => { foreach (var a in _work.GetConsumingEnumerable()) a(); }) { IsBackground = true, Name = "BadCUT titles" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public TitleImage Render(TitleSettings title, int width, int height, int visible = -1)
    {
        var done = new TaskCompletionSource<TitleImage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _work.Add(() =>
        {
            try { done.SetResult(Draw(title, width, height, visible)); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task.GetAwaiter().GetResult();
    }

    public void Dispose() => _work.CompleteAdding();

    private static Color C(string? hex, Color fallback, double opacity = 1)
    {
        Color c;
        try { c = hex == null ? fallback : (Color)ColorConverter.ConvertFromString(hex.Length == 9 && hex[0] == '#' ? "#" + hex[7..9] + hex[1..7] : hex); }
        catch { c = fallback; }                         // "#RRGGBBAA" (FFmpeg order) → WPF's "#AARRGGBB"
        return Color.FromArgb((byte)Math.Round(c.A * Math.Clamp(opacity, 0, 1)), c.R, c.G, c.B);
    }

    private static Brush B(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    /// <summary>The text as geometry, laid out (alignment, spacing) and placed in the frame; plus the text block's rectangle.</summary>
    internal static (Geometry Text, Rect Block) Layout(TitleSettings t, int width, int height, int visible = -1)
    {
        double scale = height / 1080.0, size = Math.Max(1, t.FontSize * scale);
        var family = new FontFamily(string.IsNullOrWhiteSpace(t.FontFamily) ? "Segoe UI" : t.FontFamily);
        var face = new Typeface(family, t.Italic ? FontStyles.Italic : FontStyles.Normal, t.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
        double lineHeight = family.LineSpacing * size * Math.Max(0.3, t.LineSpacing);
        double spacing = t.LetterSpacing * scale;

        FormattedText Fmt(string s) => new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, Brushes.White, 1.0);

        var lines = (t.Text ?? "").Replace("\r\n", "\n").Split('\n');
        var built = new List<(Geometry G, double W)>();
        bool typewriter = visible >= 0;
        int shown = 0;
        foreach (var line in lines)
        {
            if (Math.Abs(spacing) < 0.01 && !typewriter)
            {
                var ft = Fmt(line);
                built.Add((ft.BuildGeometry(new Point(0, 0)), ft.WidthIncludingTrailingWhitespace));
                continue;
            }
            // Letter by letter (letter spacing, or typewriter): every letter keeps its place in the full line, only the
            // first `visible` are drawn. Kerning between letters gives way to this placement.
            var group = new GeometryGroup { FillRule = FillRule.Nonzero };
            double x = 0;
            var e = StringInfo.GetTextElementEnumerator(line);
            bool first = true;
            while (e.MoveNext())
            {
                if (!first) x += spacing;
                first = false;
                var ft = Fmt(e.GetTextElement());
                if (!typewriter || shown < visible) group.Children.Add(ft.BuildGeometry(new Point(x, 0)));
                shown++;
                x += ft.WidthIncludingTrailingWhitespace;
            }
            built.Add((group, Math.Max(0, x)));
        }

        double blockW = built.Count == 0 ? 0 : built.Max(b => b.W), blockH = lineHeight * Math.Max(1, built.Count);
        double x0 = (width - blockW) * Math.Clamp(t.HorizontalAnchor, -1, 2), y0 = (height - blockH) * Math.Clamp(t.VerticalAnchor, -1, 2);
        var all = new GeometryGroup { FillRule = FillRule.Nonzero };
        for (int i = 0; i < built.Count; i++)
        {
            double dx = t.Align switch { TextAlign.Left => 0, TextAlign.Right => blockW - built[i].W, _ => (blockW - built[i].W) / 2 };
            var g = built[i].G.Clone();
            g.Transform = new TranslateTransform(x0 + dx, y0 + i * lineHeight);
            all.Children.Add(g);
        }
        all.Freeze();
        return (all, new Rect(x0, y0, blockW, blockH));
    }

    private static TitleImage Draw(TitleSettings t, int width, int height, int visible)
    {
        double scale = height / 1080.0;
        var (text, block) = Layout(t, width, height, visible);
        var root = new ContainerVisual();

        DrawingVisual Layer(Effect? effect = null)
        {
            var v = new DrawingVisual { Effect = effect };
            root.Children.Add(v);
            return v;
        }

        // Box behind the text block.
        if (!string.IsNullOrEmpty(t.BackgroundColor) && block.Width > 0)
        {
            double pad = t.BoxPadding * scale, r = t.BoxRadius * scale;
            var rect = new Rect(block.X - pad, block.Y - pad, block.Width + 2 * pad, block.Height + 2 * pad);
            using var dc = Layer().RenderOpen();
            dc.DrawRoundedRectangle(B(C(t.BackgroundColor, Colors.Black)), null, rect, r, r);
        }

        double outline = t.OutlineWidth * scale;
        Pen? outlinePen = outline > 0.05 ? new Pen(B(C(t.OutlineColor, Colors.Black)), outline * 2) { LineJoin = PenLineJoin.Round } : null;
        outlinePen?.Freeze();

        // Shadow: the letters (and outline) offset, in the shadow colour, optionally blurred.
        if (t.Shadow)
        {
            double a = t.ShadowAngle * Math.PI / 180, d = t.ShadowDistance * scale;
            var shadowBrush = B(C(t.ShadowColor, Colors.Black, t.ShadowOpacity));
            var layer = Layer(t.ShadowBlur > 0.05 ? new BlurEffect { Radius = t.ShadowBlur * scale, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality } : null);
            using var dc = layer.RenderOpen();
            dc.PushTransform(new TranslateTransform(Math.Cos(a) * d, Math.Sin(a) * d));
            dc.DrawGeometry(shadowBrush, outlinePen == null ? null : new Pen(shadowBrush, outlinePen.Thickness) { LineJoin = PenLineJoin.Round }, text);
            dc.Pop();
        }

        // Glow: the letters thickened and blurred in the glow colour.
        if (!string.IsNullOrEmpty(t.GlowColor) && t.GlowSize > 0.05)
        {
            double g = t.GlowSize * scale;
            var glowBrush = B(C(t.GlowColor, Colors.White));
            var layer = Layer(new BlurEffect { Radius = g, KernelType = KernelType.Gaussian, RenderingBias = RenderingBias.Quality });
            using var dc = layer.RenderOpen();
            dc.DrawGeometry(glowBrush, new Pen(glowBrush, g * 0.6) { LineJoin = PenLineJoin.Round }, text);
        }

        // Outline under the fill (the fill covers the stroke's inner half, so the outline sits outside the letters).
        using (var dc = Layer().RenderOpen())
        {
            if (outlinePen != null) dc.DrawGeometry(null, outlinePen, text);
            Brush fill = string.IsNullOrEmpty(t.Color2)
                ? B(C(t.Color, Colors.White))
                : new LinearGradientBrush(C(t.Color, Colors.White), C(t.Color2, Colors.White), new Point(0, block.Top), new Point(0, block.Bottom)) { MappingMode = BrushMappingMode.Absolute };
            dc.DrawGeometry(fill, null, text);
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var px = new byte[width * height * 4];
        rtb.CopyPixels(px, width * 4, 0);
        for (int i = 0; i < px.Length; i += 4)                                  // premultiplied → straight alpha
        {
            int alpha = px[i + 3];
            if (alpha is 0 or 255) continue;
            px[i] = (byte)Math.Min(255, (px[i] * 255 + alpha / 2) / alpha);
            px[i + 1] = (byte)Math.Min(255, (px[i + 1] * 255 + alpha / 2) / alpha);
            px[i + 2] = (byte)Math.Min(255, (px[i + 2] * 255 + alpha / 2) / alpha);
        }
        var ink = text.Bounds;
        return ink.IsEmpty
            ? new TitleImage(px, width, height, block.X, block.Y, block.Width, block.Height)
            : new TitleImage(px, width, height, ink.X, ink.Y, ink.Width, ink.Height);
    }
}
