using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Gpu;

namespace BadCut.App.Controls;

/// <summary>
/// Handles on the preview for the selected video clip or title: drag inside to move, a corner to scale, a side to
/// stretch, the knob above to rotate (Shift: 15° steps; Shift while moving: one axis). Everything it changes is an
/// ordinary clip parameter (Position, Scale, Width/Height, Rotation), so it is undoable, keyframes like the Inspector
/// (a key at the playhead when the parameter is animated) and exports exactly. The box is computed with the GPU
/// preview's own placement maths, so it sits on the picture.
/// </summary>
public sealed class TransformOverlay : FrameworkElement
{
    private readonly EditorSession _s;
    private readonly Func<bool> _hidden;

    private enum Part { None, Move, Corner, SideX, SideY, Rotate }

    // While dragging
    private Part _drag;
    private Guid _clipId;
    private Point _start;                      // frame pixels
    private Point _pivot;                      // the clip's centre (rotation/scale pivot), frame pixels
    private double _x0, _y0, _scale0, _rot0, _sx0, _sy0;

    private readonly Dictionary<string, Rect> _inkCache = [];

    public TransformOverlay(EditorSession s, Func<bool> hidden)
    {
        _s = s;
        _hidden = hidden;
        Focusable = false;
        s.ProjectChanged += InvalidateVisual;
        s.SelectionChanged += InvalidateVisual;
        s.PlayheadChanged += InvalidateVisual;
        s.ActiveMaskChanged += InvalidateVisual;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>The selected clip's box at the playhead (frame pixels), or null when there's nothing to handle.</summary>
    private Shape? Current()
    {
        if (_hidden()) return null;
        var c = _drag != Part.None ? _s.Sequence.FindClip(_clipId) : _s.PrimaryClip;
        if (c == null || c.Kind is not (ClipKind.Media or ClipKind.Title)) return null;
        if (_s.Sequence.FindTrackOf(c)?.Kind != TrackKind.Video) return null;
        long t = _s.Playhead;
        if (_drag == Part.None && (t < c.Start || t >= c.End)) return null;
        if (_drag == Part.None && _s.ActiveMask is Guid am && c.Masks.Any(m => m.Id == am)) return null;   // the mask editor has the preview
        t = Math.Clamp(t, c.Start, Math.Max(c.Start, c.End - 1));
        int W = _s.Project.Settings.Width, H = _s.Project.Settings.Height;
        if (PictureQuad(_s, c, t) is not { } pq) return null;
        var quad = pq.Quad;

        // Titles are frame-sized pictures: the handles go round the text itself.
        var ink = new Rect(0, 0, 1, 1);
        if (c.Kind == ClipKind.Title && c.Title is { } title && TitleInk(title, W, H) is { } r) ink = r;

        Point At(double u, double v)
        {
            var top = Vector2Lerp(quad.TopLeft, quad.TopRight, u);
            var bottom = Vector2Lerp(quad.BottomLeft, quad.BottomRight, u);
            return new Point(top.X + (bottom.X - top.X) * v, top.Y + (bottom.Y - top.Y) * v);
        }
        var centre = At(0.5, 0.5);
        return new Shape(c, At(ink.Left, ink.Top), At(ink.Right, ink.Top), At(ink.Right, ink.Bottom), At(ink.Left, ink.Bottom), centre);
    }

    /// <summary>
    /// Where a clip's picture lands in the frame at time <paramref name="t"/> (project pixels), with the GPU preview's own
    /// placement maths, and the picture's size before stretch/scale (the space masks and effects live in).
    /// </summary>
    internal static (Quad Quad, double PicW, double PicH)? PictureQuad(EditorSession s, Clip c, long t)
    {
        var settings = s.Project.Settings;
        int W = settings.Width, H = settings.Height;
        var media = s.Project.FindMedia(c.MediaId);
        if (c.Kind == ClipKind.Media && (media == null || media.Width <= 0)) return null;
        var fit = c.Kind == ClipKind.Media ? c.EffectiveFit(settings) : FrameFit.Fit;
        var crop = c.Kind == ClipKind.Media && media != null ? Cropping.Effective(c, media, t - c.Start) : CropRect.None;
        (int W, int H)? picture = crop.IsNone ? null : Cropping.PictureSize(c, media!);
        var fitted = Placement.Fitted(media, c.Kind, fit, W, H, picture);
        var (sx, sy) = Placement.Stretch(c);
        bool scaleAnimated = c.Params.TryGetValue(ParamIds.Scale, out var sc) && sc.IsAnimated;
        var quad = Placement.Corners(W, H, Placement.Stretched(fitted, sx, sy), c.Param(ParamIds.Scale, t) / 100.0, scaleAnimated,
            c.Param(ParamIds.Rotation, t), c.Param(ParamIds.PositionX, t), c.Param(ParamIds.PositionY, t), 1);
        return (quad, fitted.W, fitted.H);
    }

    private static (double X, double Y) Vector2Lerp(System.Numerics.Vector2 a, System.Numerics.Vector2 b, double t) =>
        (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    /// <summary>Where a title's text sits, as a fraction of the frame (null: no text).</summary>
    private Rect? TitleInk(TitleSettings title, int w, int h)
    {
        if (TitleRasterizer.Current is not { } rasterizer || string.IsNullOrWhiteSpace(title.Text)) return null;
        string key = System.Text.Json.JsonSerializer.Serialize(title) + "|" + w + "x" + h;
        if (!_inkCache.TryGetValue(key, out var r))
        {
            if (_inkCache.Count > 64) _inkCache.Clear();
            try
            {
                int mw = Math.Max(2, w / 2), mh = Math.Max(2, h / 2);         // half size is plenty for a box
                var img = rasterizer.Render(title, mw, mh);
                r = img.W <= 0 || img.H <= 0 ? Rect.Empty : new Rect(img.X / mw, img.Y / mh, img.W / mw, img.H / mh);
            }
            catch { r = Rect.Empty; }
            _inkCache[key] = r;
        }
        return r.IsEmpty ? null : r;
    }

    private sealed record Shape(Clip Clip, Point TL, Point TR, Point BR, Point BL, Point Centre)
    {
        public Point Mid(Point a, Point b) => new((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    }

    /// <summary>The frame's place in this control (the preview image is Uniform-stretched) and frame px → control px.</summary>
    private (Rect View, double K) View()
    {
        var st = _s.Project.Settings;
        double k = Math.Min(ActualWidth / st.Width, ActualHeight / st.Height);
        double vw = st.Width * k, vh = st.Height * k;
        return (new Rect((ActualWidth - vw) / 2, (ActualHeight - vh) / 2, vw, vh), k);
    }

    private Point ToScreen(Point f) { var (v, k) = View(); return new Point(v.X + f.X * k, v.Y + f.Y * k); }
    private Point ToFrame(Point s) { var (v, k) = View(); return new Point((s.X - v.X) / k, (s.Y - v.Y) / k); }

    private (Point P, Part Part, int Axis)[] Handles(Shape sh)
    {
        var tl = ToScreen(sh.TL); var tr = ToScreen(sh.TR); var br = ToScreen(sh.BR); var bl = ToScreen(sh.BL);
        var top = sh.Mid(tl, tr);
        var centre = sh.Mid(tl, br);
        var up = top - centre;
        up = up.Length < 1e-6 ? new Vector(0, -1) : up / up.Length;
        return
        [
            (top + up * 26, Part.Rotate, 0),
            (tl, Part.Corner, 0), (tr, Part.Corner, 0), (br, Part.Corner, 0), (bl, Part.Corner, 0),
            (top, Part.SideY, 0), (sh.Mid(bl, br), Part.SideY, 0), (sh.Mid(tl, bl), Part.SideX, 0), (sh.Mid(tr, br), Part.SideX, 0),
        ];
    }

    private Part HitPart(Point screen, out Shape? shape)
    {
        shape = Current();
        if (shape == null) return Part.None;
        foreach (var (p, part, _) in Handles(shape))
            if ((p - screen).Length <= 8) return part;
        var poly = new StreamGeometry();
        using (var g = poly.Open())
        {
            g.BeginFigure(ToScreen(shape.TL), true, true);
            g.PolyLineTo([ToScreen(shape.TR), ToScreen(shape.BR), ToScreen(shape.BL)], true, false);
        }
        return poly.FillContains(screen) ? Part.Move : Part.None;
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters p) =>
        _drag != Part.None || HitPart(p.HitPoint, out _) != Part.None ? new PointHitTestResult(this, p.HitPoint) : null;

    protected override void OnRender(DrawingContext dc)
    {
        var sh = Current();
        if (sh == null) return;
        var shadow = new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 3);
        var line = new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x4C)), 1.2);
        var pts = new[] { ToScreen(sh.TL), ToScreen(sh.TR), ToScreen(sh.BR), ToScreen(sh.BL) };
        var poly = new StreamGeometry();
        using (var g = poly.Open())
        {
            g.BeginFigure(pts[0], false, true);
            g.PolyLineTo([pts[1], pts[2], pts[3]], true, false);
        }
        dc.DrawGeometry(null, shadow, poly);
        dc.DrawGeometry(null, line, poly);
        var handles = Handles(sh);
        var top = sh.Mid(pts[0], pts[1]);
        dc.DrawLine(shadow, top, handles[0].P);
        dc.DrawLine(line, top, handles[0].P);
        var fill = Brushes.White;
        var edge = new Pen(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x28)), 1);
        foreach (var (p, part, _) in handles)
        {
            if (part == Part.Rotate) dc.DrawEllipse(fill, edge, p, 5, 5);
            else dc.DrawRectangle(part == Part.Corner ? fill : new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x4C)), edge, new Rect(p.X - 4, p.Y - 4, 8, 8));
        }
        var c = ToScreen(sh.Centre);
        dc.DrawLine(shadow, c + new Vector(-5, 0), c + new Vector(5, 0));
        dc.DrawLine(shadow, c + new Vector(0, -5), c + new Vector(0, 5));
        dc.DrawLine(line, c + new Vector(-5, 0), c + new Vector(5, 0));
        dc.DrawLine(line, c + new Vector(0, -5), c + new Vector(0, 5));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var screen = e.GetPosition(this);
        if (_drag == Part.None)
        {
            Cursor = HitPart(screen, out _) switch
            {
                Part.Move => Cursors.SizeAll,
                Part.Corner => Cursors.SizeNWSE,
                Part.SideX => Cursors.SizeWE,
                Part.SideY => Cursors.SizeNS,
                Part.Rotate => Cursors.Hand,
                _ => null,
            };
            return;
        }
        var c = _s.Project.ActiveSequence.FindClip(_clipId);
        if (c == null) { EndDrag(cancel: true); return; }
        var m = ToFrame(screen);
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        void Set(string id, double v) => ParamEdit.Set(_s.Project, c, id, v, _s.Playhead);
        switch (_drag)
        {
            case Part.Move:
            {
                double dx = m.X - _start.X, dy = m.Y - _start.Y;
                if (shift) { if (Math.Abs(dx) > Math.Abs(dy)) dy = 0; else dx = 0; }
                double x = Math.Round(_x0 + dx), y = Math.Round(_y0 + dy);
                double snap = 6 / View().K;                                   // centre lines pull within ~6 screen px
                if (Math.Abs(x) < snap) x = 0;
                if (Math.Abs(y) < snap) y = 0;
                Set(ParamIds.PositionX, x);
                Set(ParamIds.PositionY, y);
                break;
            }
            case Part.Corner:
            {
                double d0 = (_start - _pivot).Length, d = (m - _pivot).Length;
                if (d0 < 1) break;
                Set(ParamIds.Scale, Math.Clamp(Math.Round(_scale0 * d / d0, 1), 1, 800));
                break;
            }
            case Part.SideX or Part.SideY:
            {
                double a = _rot0 * Math.PI / 180, cos = Math.Cos(a), sin = Math.Sin(a);
                Vector Local(Point p) { var v = p - _pivot; return new Vector(v.X * cos + v.Y * sin, -v.X * sin + v.Y * cos); }
                var l0 = Local(_start); var l = Local(m);
                if (_drag == Part.SideX && Math.Abs(l0.X) > 1) Set(ParamIds.StretchX, Math.Clamp(Math.Round(_sx0 * Math.Abs(l.X) / Math.Abs(l0.X), 1), 5, 500));
                if (_drag == Part.SideY && Math.Abs(l0.Y) > 1) Set(ParamIds.StretchY, Math.Clamp(Math.Round(_sy0 * Math.Abs(l.Y) / Math.Abs(l0.Y), 1), 5, 500));
                break;
            }
            case Part.Rotate:
            {
                double a0 = Math.Atan2(_start.Y - _pivot.Y, _start.X - _pivot.X), a = Math.Atan2(m.Y - _pivot.Y, m.X - _pivot.X);
                double delta = (a - a0) * 180 / Math.PI;
                double r = _rot0 + delta;
                r = shift ? Math.Round(r / 15) * 15 : Math.Round(r, 1);
                while (r > 360) r -= 360;
                while (r < -360) r += 360;
                Set(ParamIds.Rotation, r);
                break;
            }
        }
        _s.History.NotifyLiveChange();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var part = HitPart(e.GetPosition(this), out var sh);
        if (part == Part.None || sh == null || _s.History.InTransaction) return;
        var c = sh.Clip;
        long t = Math.Clamp(_s.Playhead, c.Start, Math.Max(c.Start, c.End - 1));
        _clipId = c.Id;
        _start = ToFrame(e.GetPosition(this));
        _pivot = sh.Centre;
        _x0 = c.Param(ParamIds.PositionX, t); _y0 = c.Param(ParamIds.PositionY, t);
        _scale0 = c.Param(ParamIds.Scale, t); _rot0 = c.Param(ParamIds.Rotation, t);
        (_sx0, _sy0) = Placement.Stretch(c);
        _drag = part;
        _s.History.Begin(part switch
        {
            Part.Move => "Move on preview",
            Part.Corner => "Scale on preview",
            Part.SideX or Part.SideY => "Stretch on preview",
            _ => "Rotate on preview",
        });
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag != Part.None) { EndDrag(cancel: false); e.Handled = true; }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != Part.None) EndDrag(cancel: false);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _drag != Part.None) { EndDrag(cancel: true); e.Handled = true; }
    }

    private void EndDrag(bool cancel)
    {
        if (_drag == Part.None) return;
        _drag = Part.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (cancel) _s.History.Cancel(); else _s.History.Commit();
        InvalidateVisual();
    }
}
