using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Gpu;

namespace BadCut.App.Controls;

/// <summary>
/// Edits the active mask (Inspector › Masks › Edit on preview) right on the preview: drag inside to move it, a corner to
/// size it (Shift: keep its shape), the knob to rotate it (Shift: 15° steps), a dot to reshape a freehand mask. After
/// "Freehand" or "Redraw": press, draw round what you want, release. The outline is drawn through the clip's own
/// placement (the GPU's maths), so it sits on the picture however the clip is moved, scaled, rotated or stretched.
/// Every drag is one undo step; position, size and angle follow keyframes like the Inspector (a key at the playhead
/// when animated).
/// </summary>
public sealed class MaskOverlay : FrameworkElement
{
    private readonly EditorSession _s;
    private readonly Func<bool> _hidden;

    private enum Part { None, Move, Corner, Rotate, Point, Draw }
    private Part _drag;
    private int _pointIndex;
    private Point _startFrac;                                  // where the drag started, as picture fractions
    private double _x0, _y0, _w0, _h0, _rot0;
    private readonly List<Point> _trail = [];                  // freehand drawing, in screen pixels

    private static readonly Pen Line = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xD1, 0xFF)), 1.4) { DashStyle = new DashStyle([4, 3], 0) });
    private static readonly Pen Shadow = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), 3));
    private static readonly Pen Edge = Frozen(new Pen(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x28)), 1));
    private static readonly Brush Fill = Frozen(new SolidColorBrush(Color.FromRgb(0x4F, 0xD1, 0xFF)));
    private static Pen Frozen(Pen p) { p.Freeze(); return p; }
    private static Brush Frozen(Brush b) { b.Freeze(); return b; }

    public MaskOverlay(EditorSession s, Func<bool> hidden)
    {
        _s = s;
        _hidden = hidden;
        s.ProjectChanged += InvalidateVisual;
        s.SelectionChanged += () =>
        {
            if (s.ActiveMask is Guid id && s.PrimaryClip?.Masks.Any(m => m.Id == id) != true) { s.ActiveMask = null; s.DrawingMask = false; }
            InvalidateVisual();
        };
        s.PlayheadChanged += InvalidateVisual;
        s.ActiveMaskChanged += InvalidateVisual;
        SizeChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>The mask being edited, its clip, and the clip's picture placement now.</summary>
    private (Clip Clip, MaskShape Mask, Quad Quad, double PicW, double PicH, long T)? Current()
    {
        if (_hidden() || _s.ActiveMask is not Guid id) return null;
        var c = _s.PrimaryClip;
        var m = c?.Masks.FirstOrDefault(x => x.Id == id);
        if (c == null || m == null) return null;
        long t = Math.Clamp(_s.Playhead, c.Start, Math.Max(c.Start, c.End - 1));
        if (_drag == Part.None && (_s.Playhead < c.Start || _s.Playhead >= c.End)) return null;
        if (TransformOverlay.PictureQuad(_s, c, t) is not { } pq) return null;
        return (c, m, pq.Quad, pq.PicW, pq.PicH, t);
    }

    // ------------------------------------------------------------------ coordinates

    private (Rect View, double K) View()
    {
        var st = _s.Project.Settings;
        double k = Math.Min(ActualWidth / st.Width, ActualHeight / st.Height);
        return (new Rect((ActualWidth - st.Width * k) / 2, (ActualHeight - st.Height * k) / 2, st.Width * k, st.Height * k), k);
    }

    /// <summary>Picture fraction (0..1 across the clip's picture) → screen.</summary>
    private Point ToScreen(Quad q, Point f)
    {
        var (v, k) = View();
        double x = q.TopLeft.X + (q.TopRight.X - q.TopLeft.X) * f.X + (q.BottomLeft.X - q.TopLeft.X) * f.Y;
        double y = q.TopLeft.Y + (q.TopRight.Y - q.TopLeft.Y) * f.X + (q.BottomLeft.Y - q.TopLeft.Y) * f.Y;
        return new Point(v.X + x * k, v.Y + y * k);
    }

    /// <summary>Screen → picture fraction (the picture's placement is a parallelogram: solve the 2×2 system).</summary>
    private Point ToFraction(Quad q, Point screen)
    {
        var (v, k) = View();
        double fx = (screen.X - v.X) / k - q.TopLeft.X, fy = (screen.Y - v.Y) / k - q.TopLeft.Y;
        double ax = q.TopRight.X - q.TopLeft.X, ay = q.TopRight.Y - q.TopLeft.Y, bx = q.BottomLeft.X - q.TopLeft.X, by = q.BottomLeft.Y - q.TopLeft.Y;
        double det = ax * by - ay * bx;
        if (Math.Abs(det) < 1e-9) return new Point(0.5, 0.5);
        return new Point((fx * by - fy * bx) / det, (ax * fy - ay * fx) / det);
    }

    private static double V(Clip c, MaskShape m, string key, long t) => Masks.Value(c, m, key, t);

    /// <summary>A point in the mask's own frame (pixels of the picture, unrotated, around its centre) → picture fraction.</summary>
    private static Point LocalToFraction(Clip c, MaskShape m, long t, double picW, double picH, double lx, double ly)
    {
        double rot = V(c, m, "rotation", t) * Math.PI / 180, cos = Math.Cos(rot), sin = Math.Sin(rot);
        double dx = lx * cos - ly * sin, dy = lx * sin + ly * cos;            // the rasterizer's inverse rotation
        return new Point(V(c, m, "x", t) + dx / picW, V(c, m, "y", t) + dy / picH);
    }

    private static (double X, double Y) FractionToLocal(double cx, double cy, double rotDeg, double picW, double picH, Point f)
    {
        double rot = rotDeg * Math.PI / 180, cos = Math.Cos(rot), sin = Math.Sin(rot);
        double dx = (f.X - cx) * picW, dy = (f.Y - cy) * picH;
        return (dx * cos + dy * sin, -dx * sin + dy * cos);
    }

    private static List<(double X, double Y)> OutlineLocal(Clip c, MaskShape m, long t, double picW, double picH)
    {
        double a = V(c, m, "w", t) * picW / 2, b = V(c, m, "h", t) * picH / 2;
        return m.Kind switch
        {
            MaskShapeKind.Rectangle => [(-a, -b), (a, -b), (a, b), (-a, b)],
            MaskShapeKind.Ellipse => Enumerable.Range(0, 72).Select(i => (a * Math.Cos(i * Math.PI / 36), b * Math.Sin(i * Math.PI / 36))).ToList(),
            _ => m.Points.Select(p => (p.X * 2 * a, p.Y * 2 * b)).ToList(),
        };
    }

    // ------------------------------------------------------------------ handles

    private sealed record Handle(Point Screen, Part Part, int Index);

    private List<Handle> Handles((Clip Clip, MaskShape Mask, Quad Quad, double PicW, double PicH, long T) cur)
    {
        var (c, m, q, pw, ph, t) = cur;
        double a = V(c, m, "w", t) * pw / 2, b = V(c, m, "h", t) * ph / 2;
        Point S(double lx, double ly) => ToScreen(q, LocalToFraction(c, m, t, pw, ph, lx, ly));
        var list = new List<Handle>
        {
            new(S(-a, -b), Part.Corner, 0), new(S(a, -b), Part.Corner, 1), new(S(a, b), Part.Corner, 2), new(S(-a, b), Part.Corner, 3),
        };
        var top = S(0, -b);
        var centre = S(0, 0);
        var up = top - centre;
        up = up.Length < 1e-6 ? new Vector(0, -1) : up / up.Length;
        list.Add(new(top + up * 24, Part.Rotate, 0));
        if (m.Kind == MaskShapeKind.Polygon)
            for (int i = 0; i < m.Points.Count; i++) list.Add(new(S(m.Points[i].X * 2 * a, m.Points[i].Y * 2 * b), Part.Point, i));
        return list;
    }

    private Part HitPart(Point screen, out int index)
    {
        index = -1;
        if (Current() is not { } cur) return Part.None;
        if (_s.DrawingMask) return Part.Draw;
        foreach (var h in Handles(cur).OrderByDescending(h => h.Part == Part.Point))     // points win over corners
            if ((h.Screen - screen).Length <= 7) { index = h.Index; return h.Part; }
        var outline = OutlineLocal(cur.Clip, cur.Mask, cur.T, cur.PicW, cur.PicH)
            .Select(p => ToScreen(cur.Quad, LocalToFraction(cur.Clip, cur.Mask, cur.T, cur.PicW, cur.PicH, p.X, p.Y))).ToList();
        if (outline.Count < 3) return Part.None;
        var g = new StreamGeometry();
        using (var ctx = g.Open()) { ctx.BeginFigure(outline[0], true, true); ctx.PolyLineTo(outline.Skip(1).ToList(), true, false); }
        return g.FillContains(screen) ? Part.Move : Part.None;
    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters p) =>
        _drag != Part.None || HitPart(p.HitPoint, out _) != Part.None ? new PointHitTestResult(this, p.HitPoint) : null;

    protected override void OnRender(DrawingContext dc)
    {
        if (Current() is not { } cur) return;
        var (c, m, q, pw, ph, t) = cur;
        // The picture's edge, faintly, so it's clear what the mask is relative to.
        var pic = new[] { new Point(0, 0), new Point(1, 0), new Point(1, 1), new Point(0, 1) }.Select(f => ToScreen(q, f)).ToList();
        var faint = new Pen(new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)), 1);
        for (int i = 0; i < 4; i++) dc.DrawLine(faint, pic[i], pic[(i + 1) % 4]);

        if (_drag == Part.Draw || _s.DrawingMask)
        {
            if (_trail.Count > 1)
            {
                var g = new StreamGeometry();
                using (var ctx = g.Open()) { ctx.BeginFigure(_trail[0], false, false); ctx.PolyLineTo(_trail.Skip(1).ToList(), true, false); }
                dc.DrawGeometry(null, Shadow, g);
                dc.DrawGeometry(null, Line, g);
            }
            return;
        }
        var outline = OutlineLocal(c, m, t, pw, ph).Select(p => ToScreen(q, LocalToFraction(c, m, t, pw, ph, p.X, p.Y))).ToList();
        if (outline.Count >= 2)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open()) { ctx.BeginFigure(outline[0], false, true); ctx.PolyLineTo(outline.Skip(1).ToList(), true, false); }
            dc.DrawGeometry(null, Shadow, g);
            dc.DrawGeometry(null, Line, g);
        }
        var handles = Handles(cur);
        var centre = ToScreen(q, LocalToFraction(c, m, t, pw, ph, 0, 0));
        var rotate = handles.First(h => h.Part == Part.Rotate);
        dc.DrawLine(Line, ToScreen(q, LocalToFraction(c, m, t, pw, ph, 0, -V(c, m, "h", t) * ph / 2)), rotate.Screen);
        foreach (var h in handles)
        {
            if (h.Part == Part.Rotate) dc.DrawEllipse(Brushes.White, Edge, h.Screen, 5, 5);
            else if (h.Part == Part.Point) dc.DrawEllipse(Fill, Edge, h.Screen, 4, 4);
            else dc.DrawRectangle(m.Kind == MaskShapeKind.Polygon ? Brushes.Transparent : Brushes.White, m.Kind == MaskShapeKind.Polygon ? faint : Edge,
                new Rect(h.Screen.X - 4, h.Screen.Y - 4, 8, 8));
        }
        dc.DrawLine(Line, centre + new Vector(-5, 0), centre + new Vector(5, 0));
        dc.DrawLine(Line, centre + new Vector(0, -5), centre + new Vector(0, 5));
    }

    // ------------------------------------------------------------------ dragging

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var part = HitPart(e.GetPosition(this), out int index);
        if (part == Part.None || Current() is not { } cur || _s.History.InTransaction) return;
        var (c, m, q, pw, ph, t) = cur;
        _drag = part;
        _pointIndex = index;
        _startFrac = ToFraction(q, e.GetPosition(this));
        _x0 = V(c, m, "x", t); _y0 = V(c, m, "y", t); _w0 = V(c, m, "w", t); _h0 = V(c, m, "h", t); _rot0 = V(c, m, "rotation", t);
        _trail.Clear();
        if (part == Part.Draw) _trail.Add(e.GetPosition(this));
        _s.History.Begin(part switch
        {
            Part.Move => "Move mask", Part.Corner => "Size mask", Part.Rotate => "Rotate mask", Part.Point => "Reshape mask", _ => "Draw mask",
        });
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var screen = e.GetPosition(this);
        if (_drag == Part.None)
        {
            Cursor = HitPart(screen, out _) switch
            {
                Part.Draw => Cursors.Pen, Part.Move => Cursors.SizeAll, Part.Corner => Cursors.SizeNWSE, Part.Rotate => Cursors.Hand, Part.Point => Cursors.Cross, _ => null,
            };
            return;
        }
        if (Current() is not { } cur) return;
        var (c, m, q, pw, ph, t) = cur;
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var f = ToFraction(q, screen);
        void Set(string key, double v) => ParamEdit.Set(_s.Project, c, m.ParamId(key), v, _s.Playhead);
        switch (_drag)
        {
            case Part.Draw:
                if ((_trail[^1] - screen).Length >= 4) _trail.Add(screen);
                InvalidateVisual();
                return;
            case Part.Move:
                Set("x", Math.Round(_x0 + f.X - _startFrac.X, 4));
                Set("y", Math.Round(_y0 + f.Y - _startFrac.Y, 4));
                break;
            case Part.Corner:
            {
                var (lx, ly) = FractionToLocal(_x0, _y0, _rot0, pw, ph, f);
                double w = Math.Max(0.005, 2 * Math.Abs(lx) / pw), h = Math.Max(0.005, 2 * Math.Abs(ly) / ph);
                if (shift && _w0 > 0 && _h0 > 0) { double k = Math.Max(w / _w0, h / _h0); w = _w0 * k; h = _h0 * k; }
                Set("w", Math.Round(w, 4));
                Set("h", Math.Round(h, 4));
                break;
            }
            case Part.Rotate:
            {
                double ax = (_startFrac.X - _x0) * pw, ay = (_startFrac.Y - _y0) * ph, bx = (f.X - _x0) * pw, by = (f.Y - _y0) * ph;
                double r = _rot0 + (Math.Atan2(by, bx) - Math.Atan2(ay, ax)) * 180 / Math.PI;
                r = shift ? Math.Round(r / 15) * 15 : Math.Round(r, 1);
                while (r > 360) r -= 360;
                while (r < -360) r += 360;
                Set("rotation", r);
                break;
            }
            case Part.Point when _pointIndex >= 0 && _pointIndex < m.Points.Count:
            {
                var (lx, ly) = FractionToLocal(_x0, _y0, _rot0, pw, ph, f);
                double a = _w0 * pw / 2, b = _h0 * ph / 2;
                m.Points[_pointIndex] = new MaskPoint(Math.Round(lx / (2 * a), 4), Math.Round(ly / (2 * b), 4));
                break;
            }
        }
        _s.History.NotifyLiveChange();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag == Part.None) return;
        if (_drag == Part.Draw) FinishDrawing();
        End(cancel: false);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag != Part.None) End(cancel: false);
    }

    /// <summary>The drawn trail becomes the freehand mask: its box sets the place and size, the points its shape.</summary>
    private void FinishDrawing()
    {
        if (Current() is not { } cur) return;
        var (c, m, q, pw, ph, t) = cur;
        if (_trail.Count < 3) return;                                       // a click, not a shape: leave it
        var fr = _trail.Select(p => ToFraction(q, p)).ToList();
        double minX = fr.Min(p => p.X), maxX = fr.Max(p => p.X), minY = fr.Min(p => p.Y), maxY = fr.Max(p => p.Y);
        double w = Math.Max(0.01, maxX - minX), h = Math.Max(0.01, maxY - minY), cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        // Keep the shape light: drop points closer than ~1 % of the box to the last one kept.
        var pts = new List<MaskPoint>();
        foreach (var p in fr)
        {
            var mp = new MaskPoint(Math.Round((p.X - cx) / w, 4), Math.Round((p.Y - cy) / h, 4));
            if (pts.Count == 0 || Math.Abs(mp.X - pts[^1].X) + Math.Abs(mp.Y - pts[^1].Y) > 0.012) pts.Add(mp);
        }
        if (pts.Count < 3) return;
        m.Points = pts;
        m.Kind = MaskShapeKind.Polygon;
        foreach (var (key, v) in new[] { ("x", cx), ("y", cy), ("w", w), ("h", h), ("rotation", 0.0) })
            ParamEdit.Set(_s.Project, c, m.ParamId(key), Math.Round(v, 4), _s.Playhead);
        _s.DrawingMask = false;
    }

    private void End(bool cancel)
    {
        bool wasDrawing = _drag == Part.Draw;
        _drag = Part.None;
        _trail.Clear();
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (cancel) _s.History.Cancel(); else _s.History.Commit();
        if (wasDrawing) { var id = _s.ActiveMask; _s.ActiveMask = null; _s.ActiveMask = id; }   // let the Inspector drop its "draw" note
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && _drag != Part.None) { End(cancel: true); e.Handled = true; }
    }
}
