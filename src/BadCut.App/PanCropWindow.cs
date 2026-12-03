using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadCut.App.Controls;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.App;

/// <summary>
/// Event Pan/Crop (Vegas-style): the clip's whole picture with the part that's used framed. Drag inside the frame to
/// pan, drag a corner or edge to crop; "Keep shape" holds the frame's proportions (needed for smooth Ken Burns moves).
/// The keyframe lane below animates it: once there's a keyframe, every change sets one at the cursor.
/// Lives as long as the clip does; follows the timeline playhead.
/// </summary>
public sealed class PanCropWindow : Window
{
    private static readonly string[] Ids = [ParamIds.CropLeft, ParamIds.CropTop, ParamIds.CropRight, ParamIds.CropBottom];

    private readonly EditorSession _s;
    private readonly PreviewController _preview;
    private readonly Guid _clipId;
    private readonly CropCanvas _canvas;
    private readonly KeyframeLane _lane;
    private readonly TextBox[] _boxes = new TextBox[4];
    private readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _keepShape = new() { Content = "Keep shape", IsChecked = true, Margin = new Thickness(0, 10, 0, 0), ToolTip = "Corners keep the frame's proportions. Keep it on for moves: the export holds the starting shape." };
    private long _frameRequest;
    private bool _updating;

    public PanCropWindow(Window owner, EditorSession s, PreviewController preview, Guid clipId)
    {
        Owner = owner;
        _s = s; _preview = preview; _clipId = clipId;
        Width = 980; Height = 680;
        MinWidth = 700; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Background = Res("Bg1");
        Foreground = Res("Text");
        FontFamily = (FontFamily)Application.Current.Resources["UiFont"];
        FontSize = 12.5;
        UseLayoutRounding = true;

        var root = new DockPanel { Margin = new Thickness(12) };

        // Left: numbers, presets, info.
        var left = new StackPanel { Width = 210, Margin = new Thickness(0, 0, 12, 0) };
        left.Children.Add(new TextBlock { Text = "Crop (% of the picture)", Style = (Style)Application.Current.Resources["SectionHeader"] });
        string[] labels = ["Left", "Top", "Right", "Bottom"];
        for (int i = 0; i < 4; i++)
        {
            var row = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
            var l = new TextBlock { Text = labels[i], Width = 70, VerticalAlignment = VerticalAlignment.Center };
            var box = _boxes[i] = new TextBox { Width = 80, HorizontalAlignment = HorizontalAlignment.Left };
            int k = i;
            box.LostFocus += (_, _) => TypedValue(k);
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) TypedValue(k); };
            row.Children.Add(l); row.Children.Add(box);
            left.Children.Add(row);
        }
        left.Children.Add(_keepShape);
        left.Children.Add(new TextBlock { Text = "Frame", Style = (Style)Application.Current.Resources["SectionHeader"], Margin = new Thickness(0, 14, 0, 0) });
        var presets = new WrapPanel();
        void P(string text, string tip, Func<CropRect> rect)
        {
            var b = new Button { Content = text, ToolTip = tip, Margin = new Thickness(0, 4, 4, 0), Padding = new Thickness(8, 2, 8, 2), Style = (Style)Application.Current.Resources["SecondaryButton"] };
            b.Click += (_, _) => Apply("Pan/Crop: " + text, rect());
            presets.Children.Add(b);
        }
        P("Whole picture", "No crop", () => CropRect.None);
        P("Frame shape", "The biggest centred part with the project frame's shape (no bars)", () => Shaped(_s.Project.Settings.Width / (double)_s.Project.Settings.Height));
        P("16:9", "Biggest centred 16:9 part", () => Shaped(16 / 9.0));
        P("9:16", "Biggest centred vertical part (Shorts, Reels)", () => Shaped(9 / 16.0));
        P("1:1", "Biggest centred square", () => Shaped(1));
        P("4:5", "Biggest centred 4:5 part (Instagram)", () => Shaped(4 / 5.0));
        left.Children.Add(presets);
        _info.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        left.Children.Add(_info);
        DockPanel.SetDock(left, Dock.Left);
        root.Children.Add(left);

        // Bottom: the keyframe lane.
        _lane = new KeyframeLane(s, clipId, [new KeyframeRow("Pan/Crop", Ids)]) { Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(_lane, Dock.Bottom);
        root.Children.Add(_lane);

        // Centre: the picture and the frame.
        _canvas = new CropCanvas(this);
        root.Children.Add(new Border { Background = Brushes.Black, Child = _canvas });
        Content = root;

        s.ProjectChanged += OnProjectChanged;
        s.PlayheadChanged += OnPlayheadChanged;
        Closed += (_, _) => { s.ProjectChanged -= OnProjectChanged; s.PlayheadChanged -= OnPlayheadChanged; };
        Loaded += (_, _) => { OnProjectChanged(); RequestFrame(); };
        PreviewKeyDown += (_, e) =>
        {
            if (Keyboard.FocusedElement is TextBox) return;
            if (e.Key == Key.Escape) { Close(); e.Handled = true; }
            else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control) { _s.History.Undo(); e.Handled = true; }
            else if ((e.Key == Key.Y && Keyboard.Modifiers == ModifierKeys.Control) || (e.Key == Key.Z && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))) { _s.History.Redo(); e.Handled = true; }
        };
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    internal Clip? Clip => _s.Sequence.AllClips.FirstOrDefault(c => c.Id == _clipId);
    internal MediaAsset? Media => Clip is { } c ? _s.Project.FindMedia(c.MediaId) : null;
    internal long Local => Clip is { } c ? Math.Clamp(FrameRates.SnapToFrame(_s.Playhead, _s.Fps) - c.Start, 0, c.Duration) : 0;
    internal CropRect Current => Clip is { } c ? Cropping.At(c, Local) : CropRect.None;
    internal bool KeepShape => _keepShape.IsChecked == true;

    /// <summary>The shape (width / height, in pixels) the frame must keep: an animated crop keeps its starting shape.</summary>
    internal double? LockedAspect(CropRect r)
    {
        if (!KeepShape || Media is not { Width: > 0, Height: > 0 } m) return null;
        var basis = Clip is { } c && Cropping.IsAnimated(c) ? Cropping.At(c, 0) : r;
        return basis.Width * m.Width / (basis.Height * m.Height);
    }

    private void OnProjectChanged()
    {
        if (Clip is not { } c || Media is not { } m) { Close(); return; }
        Title = $"Pan/Crop — {c.Name}";
        RefreshValues();
        _lane.Refresh();
        _canvas.InvalidateVisual();
    }

    private void OnPlayheadChanged()
    {
        RefreshValues();
        _lane.Refresh();
        _canvas.InvalidateVisual();
        RequestFrame();
    }

    private void RefreshValues()
    {
        if (Media is not { } m) return;
        var r = Current;
        _updating = true;
        double[] v = [r.Left, r.Top, r.Right, r.Bottom];
        for (int i = 0; i < 4; i++) if (!_boxes[i].IsKeyboardFocused) _boxes[i].Text = (v[i] * 100).ToString("0.0", CultureInfo.CurrentCulture);
        _updating = false;
        int pw = (int)Math.Round(r.Width * m.Width), ph = (int)Math.Round(r.Height * m.Height);
        bool animated = Clip is { } c && Cropping.IsAnimated(c);
        _info.Text = $"Showing {pw} × {ph} px of {m.Width} × {m.Height}" + (ph > 0 ? $" · shape {pw / (double)ph:0.###}:1" : "") +
            (animated ? "\nAnimated: changes set a keyframe at the cursor." : "\nAdd a keyframe in the lane below to animate (pan and zoom).") +
            (Clip is { } cl && Cropping.ChangesShape(cl, m) ? "\n⚠ The frame changes shape between keyframes; the export keeps the starting shape." : "");
    }

    private void TypedValue(int i)
    {
        if (_updating || Clip is null) return;
        if (!double.TryParse(_boxes[i].Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)) { RefreshValues(); return; }
        var r = Current;
        double v = Math.Clamp(pct / 100, 0, 0.99);
        var n = i switch { 0 => r with { Left = v }, 1 => r with { Top = v }, 2 => r with { Right = v }, _ => r with { Bottom = v } };
        if (Math.Abs((i switch { 0 => r.Left, 1 => r.Top, 2 => r.Right, _ => r.Bottom }) - v) < 1e-9) return;
        Apply("Pan/Crop", Cropping.Clamp(n));
    }

    /// <summary>The biggest centred part with the given shape (width / height in pixels).</summary>
    private CropRect Shaped(double aspect)
    {
        if (Media is not { Width: > 0, Height: > 0 } m) return CropRect.None;
        double w = 1, h = m.Width / aspect / m.Height;
        if (h > 1) { h = 1; w = aspect * m.Height / m.Width; }
        return new CropRect((1 - w) / 2, (1 - h) / 2, (1 - w) / 2, (1 - h) / 2);
    }

    /// <summary>One undoable change of the frame (keyframe at the cursor when animated).</summary>
    internal void Apply(string label, CropRect r) =>
        _s.Execute(label, p => { if (p.ActiveSequence.AllClips.FirstOrDefault(x => x.Id == _clipId) is { } c) Write(c, r); });

    /// <summary>A live change during a drag (inside a transaction the canvas opened).</summary>
    internal void ApplyLive(CropRect r)
    {
        if (Clip is not { } c) return;
        Write(c, r);
        _s.History.NotifyLiveChange();
    }

    internal void BeginDrag() => _s.History.Begin("Pan/Crop");
    internal void EndDrag() => _s.History.Commit();

    private void Write(Clip c, CropRect r)
    {
        r = Cropping.Clamp(r);
        KeyframeOps.SetValues(c, Local, new Dictionary<string, double>
        {
            [ParamIds.CropLeft] = Math.Round(r.Left * 100, 3), [ParamIds.CropTop] = Math.Round(r.Top * 100, 3),
            [ParamIds.CropRight] = Math.Round(r.Right * 100, 3), [ParamIds.CropBottom] = Math.Round(r.Bottom * 100, 3),
        });
    }

    // ------------------------------------------------------------------ the picture

    internal BitmapSource? Picture { get; private set; }

    private async void RequestFrame()
    {
        if (Clip is not { } c || Media is not { } m || m.IsMissing) return;
        long id = ++_frameRequest;
        long t = Math.Clamp(_s.Playhead, c.Start, c.End - 1);
        long source = c.SourceTimeAt(t, m.Duration);
        try
        {
            if (_preview.Gpu is not { } gpu) return;
            var f = await gpu.Frames.GetFrameAsync(m.Path, source);
            if (id != _frameRequest) return;
            BitmapSource bmp = BitmapSource.Create(f.Width, f.Height, 96, 96, PixelFormats.Bgra32, null, f.Bgra, f.Width * 4);
            if (m.Rotation % 360 != 0) bmp = new TransformedBitmap(bmp, new RotateTransform(m.Rotation));   // show it upright
            bmp.Freeze();
            Picture = bmp;
            _canvas.InvalidateVisual();
        }
        catch (Exception ex) { App.Log("PANCROP", ex.Message); }
    }
}

/// <summary>The picture with the crop frame on top: dimmed outside, thirds inside, handles to drag.</summary>
internal sealed class CropCanvas : FrameworkElement
{
    private enum Grip { None, Move, L, T, R, B, TL, TR, BL, BR }

    private readonly PanCropWindow _w;
    private Grip _grip;
    private Point _start;
    private CropRect _startRect;
    private readonly Brush _dim = Palette.B(Colors.Black, 0.6);
    private readonly Pen _frame = Palette.P(Palette.B("C.Accent"), 2), _thirds = Palette.P(Palette.B(Colors.White, 0.35), 1);

    public CropCanvas(PanCropWindow w)
    {
        _w = w;
        ClipToBounds = true;
    }

    /// <summary>Where the whole picture is drawn (fitted, centred).</summary>
    private Rect PictureRect()
    {
        if (_w.Media is not { Width: > 0, Height: > 0 } m) return Rect.Empty;
        double pad = 16, aw = Math.Max(1, ActualWidth - 2 * pad), ah = Math.Max(1, ActualHeight - 2 * pad);
        double s = Math.Min(aw / m.Width, ah / m.Height);
        double w = m.Width * s, h = m.Height * s;
        return new Rect((ActualWidth - w) / 2, (ActualHeight - h) / 2, w, h);
    }

    private static Rect FrameRect(Rect pic, CropRect r) =>
        new(pic.X + r.Left * pic.Width, pic.Y + r.Top * pic.Height, Math.Max(1, r.Width * pic.Width), Math.Max(1, r.Height * pic.Height));

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        var pic = PictureRect();
        if (pic.IsEmpty) return;
        if (_w.Picture is { } bmp) dc.DrawImage(bmp, pic);
        else dc.DrawRectangle(Palette.B("C.Bg2"), null, pic);
        var f = FrameRect(pic, _w.Current);
        var outside = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(pic), new RectangleGeometry(f));
        dc.DrawGeometry(_dim, null, outside);
        for (int i = 1; i <= 2; i++)
        {
            dc.DrawLine(_thirds, new Point(f.X + f.Width * i / 3, f.Y), new Point(f.X + f.Width * i / 3, f.Bottom));
            dc.DrawLine(_thirds, new Point(f.X, f.Y + f.Height * i / 3), new Point(f.Right, f.Y + f.Height * i / 3));
        }
        dc.DrawRectangle(null, _frame, f);
        foreach (var p in Handles(f)) dc.DrawRectangle(Brushes.White, Palette.P(Brushes.Black, 1), new Rect(p.X - 4, p.Y - 4, 8, 8));
    }

    private static IEnumerable<Point> Handles(Rect f)
    {
        double cx = f.X + f.Width / 2, cy = f.Y + f.Height / 2;
        return [f.TopLeft, new(cx, f.Y), f.TopRight, new(f.Right, cy), f.BottomRight, new(cx, f.Bottom), f.BottomLeft, new(f.X, cy)];
    }

    private Grip HitTest(Point p, Rect f)
    {
        bool Near(Point h) => Math.Abs(p.X - h.X) <= 7 && Math.Abs(p.Y - h.Y) <= 7;
        double cx = f.X + f.Width / 2, cy = f.Y + f.Height / 2;
        if (Near(f.TopLeft)) return Grip.TL;
        if (Near(f.TopRight)) return Grip.TR;
        if (Near(f.BottomLeft)) return Grip.BL;
        if (Near(f.BottomRight)) return Grip.BR;
        if (Near(new(cx, f.Y))) return Grip.T;
        if (Near(new(cx, f.Bottom))) return Grip.B;
        if (Near(new(f.X, cy))) return Grip.L;
        if (Near(new(f.Right, cy))) return Grip.R;
        return f.Contains(p) ? Grip.Move : Grip.None;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var pic = PictureRect();
        if (pic.IsEmpty) return;
        var p = e.GetPosition(this);
        if (!IsMouseCaptured)
        {
            Cursor = HitTest(p, FrameRect(pic, _w.Current)) switch
            {
                Grip.Move => Cursors.SizeAll, Grip.L or Grip.R => Cursors.SizeWE, Grip.T or Grip.B => Cursors.SizeNS,
                Grip.TL or Grip.BR => Cursors.SizeNWSE, Grip.TR or Grip.BL => Cursors.SizeNESW, _ => Cursors.Arrow,
            };
            return;
        }
        double dx = (p.X - _start.X) / pic.Width, dy = (p.Y - _start.Y) / pic.Height;
        _w.ApplyLive(Drag(_startRect, _grip, dx, dy, _w.LockedAspect(_startRect), _w.Media!));
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var pic = PictureRect();
        if (pic.IsEmpty || _w.Clip == null) return;
        _start = e.GetPosition(this);
        _startRect = _w.Current;
        _grip = HitTest(_start, FrameRect(pic, _startRect));
        if (_grip == Grip.None) return;
        _w.BeginDrag();
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        _w.EndDrag();
        _grip = Grip.None;
    }

    /// <summary>The new frame after dragging <paramref name="g"/> by (dx, dy) (fractions of the picture).</summary>
    private static CropRect Drag(CropRect r, Grip g, double dx, double dy, double? aspect, MediaAsset m)
    {
        double l = r.Left, t = r.Top, x2 = 1 - r.Right, y2 = 1 - r.Bottom;
        if (g == Grip.Move)
        {
            double w = x2 - l, h = y2 - t;
            l = Math.Clamp(l + dx, 0, 1 - w); t = Math.Clamp(t + dy, 0, 1 - h);
            return new CropRect(l, t, 1 - l - w, 1 - t - h);
        }
        if (g is Grip.L or Grip.TL or Grip.BL) l = Math.Clamp(l + dx, 0, x2 - Cropping.MinSize);
        if (g is Grip.R or Grip.TR or Grip.BR) x2 = Math.Clamp(x2 + dx, l + Cropping.MinSize, 1);
        if (g is Grip.T or Grip.TL or Grip.TR) t = Math.Clamp(t + dy, 0, y2 - Cropping.MinSize);
        if (g is Grip.B or Grip.BL or Grip.BR) y2 = Math.Clamp(y2 + dy, t + Cropping.MinSize, 1);

        if (aspect is double a)
        {
            // Keep the shape: the dragged side decides the size; the frame grows from the opposite corner/side,
            // and shrinks to fit inside the picture if it has to.
            double pw = (x2 - l) * m.Width, ph = (y2 - t) * m.Height;
            bool byWidth = g is Grip.L or Grip.R || (g is not (Grip.T or Grip.B) && Math.Abs(dx) * m.Width >= Math.Abs(dy) * m.Height);
            if (byWidth) ph = pw / a; else pw = ph * a;
            double w = pw / m.Width, h = ph / m.Height;
            double ax = g is Grip.L or Grip.TL or Grip.BL ? x2 : g is Grip.T or Grip.B ? (l + x2) / 2 : l;   // fixed x
            double ay = g is Grip.T or Grip.TL or Grip.TR ? y2 : g is Grip.L or Grip.R ? (t + y2) / 2 : t;   // fixed y
            double fx = g is Grip.L or Grip.TL or Grip.BL ? 1 : g is Grip.T or Grip.B ? 0.5 : 0;
            double fy = g is Grip.T or Grip.TL or Grip.TR ? 1 : g is Grip.L or Grip.R ? 0.5 : 0;
            double maxW = Math.Min(fx > 0 ? ax / fx : double.MaxValue, fx < 1 ? (1 - ax) / (1 - fx) : double.MaxValue);
            double maxH = Math.Min(fy > 0 ? ay / fy : double.MaxValue, fy < 1 ? (1 - ay) / (1 - fy) : double.MaxValue);
            double k = Math.Min(1, Math.Min(maxW / w, maxH / h));
            w *= k; h *= k;
            l = ax - fx * w; t = ay - fy * h; x2 = l + w; y2 = t + h;
        }
        return new CropRect(l, t, 1 - x2, 1 - y2);
    }
}
