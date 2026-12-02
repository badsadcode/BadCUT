using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.App.Controls;

/// <summary>
/// The Trimmer tab (Vegas-style): the picture of one file, a bar with its waveform, In/Out marks and cursor, and the
/// buttons to mark and add. Drag the picture to the timeline to place just the marked part.
/// Keys while the tab is open: Space play/stop, I / O marks, A add at the playhead, ←/→ frames, Home/End, J/K/L.
/// </summary>
public sealed class TrimmerView : Grid
{
    private TrimmerController _t = null!;
    private Func<MediaAsset, int, float[]?> _waveform = null!;
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _message = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(30), FontSize = 14 };
    private readonly TextBlock _title = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _time = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 15 };
    private readonly TextBlock _marks = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11.5, Margin = new Thickness(12, 0, 0, 0) };
    private readonly TrimmerBar _bar = new() { Height = 54 };
    private TextBlock _playGlyph = null!;
    private Point _dragStart;

    /// <summary>Asked to add the marked part at the playhead (A / the button).</summary>
    public event Action? AddRequested;

    public TrimmerView()
    {
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        RowDefinitions.Add(new RowDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
        Background = Res("Bg1");
        Focusable = true;

        var header = new Border { BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Child = new DockPanel { Margin = new Thickness(10, 0, 10, 0) } };
        var hd = (DockPanel)header.Child;
        var hint = new TextBlock { Text = "I / O mark · A add · drag the picture to the timeline", VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(12, 0, 0, 0) };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        DockPanel.SetDock(hint, Dock.Right);
        hd.Children.Add(hint);
        DockPanel.SetDock(_marks, Dock.Right);
        hd.Children.Add(_marks);
        _title.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        hd.Children.Add(_title);
        Children.Add(header);

        var picture = new Grid { Background = Brushes.Black, ClipToBounds = true, Cursor = Cursors.Hand };
        picture.Children.Add(_image);
        _message.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        picture.Children.Add(_message);
        SetRow(picture, 1);
        Children.Add(picture);
        picture.MouseLeftButtonDown += (_, e) => { _dragStart = e.GetPosition(this); Focus(); };
        picture.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || _t.Media == null || _t.Duration <= 0) return;
            var p = e.GetPosition(this);
            if (Math.Abs(p.X - _dragStart.X) < 6 && Math.Abs(p.Y - _dragStart.Y) < 6) return;
            _t.Stop();
            var sel = _t.Selection;
            var data = new DataObject("BadCut.Media", _t.Media.Id.ToString());
            data.SetData("BadCut.TrimRange", $"{sel.In};{sel.Out}");
            DragDrop.DoDragDrop(picture, data, DragDropEffects.Copy);
        };

        var barHost = new Border { BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0), Child = _bar, Background = Res("Bg0") };
        SetRow(barHost, 2);
        Children.Add(barHost);

        var bottom = new Border { BorderBrush = Res("BorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0) };
        var g = new Grid { Margin = new Thickness(12, 0, 12, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _time.FontFamily = (FontFamily)Application.Current.Resources["MonoFont"];
        _marks.FontFamily = _time.FontFamily;
        _marks.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        left.Children.Add(_time);
        g.Children.Add(left);

        var transport = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        Button B(string glyph, string tip, Action a, double size = 14)
        {
            var tb = new TextBlock { Text = glyph, Style = (Style)Application.Current.Resources["Icon"], FontSize = size };
            var b = new Button { Content = tb, ToolTip = tip, Width = 34, Height = 30, Padding = new Thickness(0), Margin = new Thickness(2, 0, 2, 0) };
            b.Click += (_, _) => { a(); Focus(); };
            transport.Children.Add(b);
            return b;
        }
        Button T(string text, string tip, Action a)
        {
            var b = new Button { Content = text, ToolTip = tip, Height = 30, Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(2, 0, 2, 0) };
            b.Click += (_, _) => { a(); Focus(); };
            transport.Children.Add(b);
            return b;
        }
        T("In", "Mark In at the cursor (I)", () => _t.SetIn());
        B("\uE892", "Previous frame (←)", () => _t.Step(-1), 12);
        _playGlyph = (TextBlock)B("\uE768", "Play / stop (Space)", () => _t.TogglePlay(), 18).Content;
        B("\uE893", "Next frame (→)", () => _t.Step(1), 12);
        T("Out", "Mark Out at the cursor (O)", () => _t.SetOut());
        B("\uE894", "Clear marks", () => _t.ClearMarks(), 12);
        SetColumn(transport, 1);
        g.Children.Add(transport);

        var add = new Button { Style = (Style)Application.Current.Resources["AccentButton"], ToolTip = "Put the marked part on the timeline at the playhead (A)", VerticalAlignment = VerticalAlignment.Center };
        add.Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = "\uE710", Style = (Style)Application.Current.Resources["Icon"], FontSize = 11, Margin = new Thickness(0, 0, 6, 0) }, new TextBlock { Text = "Add to timeline" } } };
        add.Click += (_, _) => { AddRequested?.Invoke(); Focus(); };
        SetColumn(add, 2);
        g.Children.Add(add);
        bottom.Child = g;
        SetRow(bottom, 3);
        Children.Add(bottom);
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    public void Attach(TrimmerController t, Func<MediaAsset, int, float[]?> waveform)
    {
        _t = t;
        _waveform = waveform;
        _bar.Attach(t, waveform);
        t.Changed += Refresh;
        t.FrameReady += (bmp, msg) =>
        {
            _image.Source = bmp;
            _message.Text = bmp == null ? msg : "";
        };
        Refresh();
        t.RequestFrame();
    }

    /// <summary>Waveforms arrive in the background: redraw the bar when they do.</summary>
    public void InvalidateWaveform() => _bar.InvalidateVisual();

    private void Refresh()
    {
        var m = _t.Media;
        _title.Text = m == null ? "Trimmer" : $"Trimmer · {m.Name}";
        _title.ToolTip = m?.Path;
        _playGlyph.Text = _t.IsPlaying ? "\uE769" : "\uE768";
        if (m == null || _t.Duration <= 0) { _time.Text = ""; _marks.Text = ""; _bar.InvalidateVisual(); return; }
        _time.Text = Timecode.Format(_t.Position, _t.Fps);
        var s = _t.Selection;
        _marks.Text = _t.MarkIn == null && _t.MarkOut == null
            ? $"whole file · {Timecode.Format(_t.Duration, _t.Fps)}"
            : $"In {Timecode.Format(s.In, _t.Fps)} · Out {Timecode.Format(s.Out, _t.Fps)} · {Timecode.Format(s.Length, _t.Fps)}";
        _bar.InvalidateVisual();
    }

    /// <summary>The Trimmer's keys. Returns true when handled.</summary>
    public bool HandleKey(Key key, ModifierKeys mods)
    {
        if (mods != ModifierKeys.None) return false;
        switch (key)
        {
            case Key.Space: _t.TogglePlay(); return true;
            case Key.I: _t.SetIn(); return true;
            case Key.O: _t.SetOut(); return true;
            case Key.A: AddRequested?.Invoke(); return true;
            case Key.Left: _t.Step(-1); return true;
            case Key.Right: _t.Step(1); return true;
            case Key.Home: _t.Seek(0); return true;
            case Key.End: _t.Seek(_t.Duration); return true;
            case Key.J: _t.Seek(_t.Position - Flicks.PerSecond); return true;
            case Key.K: _t.Stop(); return true;
            case Key.L: if (!_t.IsPlaying) _t.TogglePlay(); return true;
            default: return false;
        }
    }
}

/// <summary>The Trimmer's strip: waveform of the whole file, the marked part highlighted, the cursor; click/drag to scrub.</summary>
internal sealed class TrimmerBar : FrameworkElement
{
    private TrimmerController? _t;
    private Func<MediaAsset, int, float[]?>? _waveform;
    private readonly Brush _accent = Palette.B("C.Accent"), _dim = Palette.B("C.TextFaint"), _wave = Palette.B(Palette.C("C.Good"), 0.55);
    private readonly Brush _selection = Palette.B(Palette.C("C.Accent"), 0.22), _outside = Palette.B(Colors.Black, 0.35);
    private readonly Pen _cursor = Palette.P(Brushes.White, 1.5), _markPen = Palette.P(Palette.B("C.Accent"), 2);

    public void Attach(TrimmerController t, Func<MediaAsset, int, float[]?> waveform)
    {
        _t = t;
        _waveform = waveform;
        Cursor = Cursors.IBeam;
    }

    private double X(long t) => _t!.Duration <= 0 ? 0 : t / (double)_t.Duration * ActualWidth;
    private long T(double x) => (long)(Math.Clamp(x / Math.Max(1, ActualWidth), 0, 1) * (_t?.Duration ?? 0));

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));       // hit-testable everywhere
        if (_t?.Media is not { } m || _t.Duration <= 0) return;
        double w = ActualWidth, h = ActualHeight, mid = h / 2;

        if (m.AudioStreamCount > 0 && _waveform!(m, 0) is { Length: > 0 } peaks)
        {
            int perSecond = BadCut.Media.MediaCache.PeaksPerSecond;
            var g = new StreamGeometry();
            using (var c = g.Open())
                for (int px = 0; px < (int)w; px++)
                {
                    int a = (int)(Flicks.ToSeconds(T(px)) * perSecond), b = Math.Max(a + 1, (int)(Flicks.ToSeconds(T(px + 1)) * perSecond));
                    float peak = 0;
                    for (int i = a; i < b && i < peaks.Length; i++) peak = Math.Max(peak, peaks[i]);
                    double ph = Math.Max(0.5, peak * (h - 10) / 2);
                    c.BeginFigure(new Point(px + 0.5, mid - ph), false, false);
                    c.LineTo(new Point(px + 0.5, mid + ph), true, false);
                }
            g.Freeze();
            dc.DrawGeometry(null, new Pen(_wave, 1), g);
        }
        else dc.DrawLine(Palette.P(_dim, 1), new Point(0, mid), new Point(w, mid));

        if (_t.MarkIn != null || _t.MarkOut != null)
        {
            var s = _t.Selection;
            dc.DrawRectangle(_outside, null, new Rect(0, 0, X(s.In), h));
            dc.DrawRectangle(_outside, null, new Rect(X(s.Out), 0, Math.Max(0, w - X(s.Out)), h));
            dc.DrawRectangle(_selection, null, new Rect(X(s.In), 0, Math.Max(1, X(s.Out) - X(s.In)), h));
            if (_t.MarkIn != null) dc.DrawLine(_markPen, new Point(X(s.In), 0), new Point(X(s.In), h));
            if (_t.MarkOut != null) dc.DrawLine(_markPen, new Point(X(s.Out), 0), new Point(X(s.Out), h));
        }
        double cx = X(_t.Position);
        dc.DrawLine(_cursor, new Point(cx, 0), new Point(cx, h));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (_t == null) return;
        CaptureMouse();
        _t.Seek(T(e.GetPosition(this).X));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured && _t != null) _t.Seek(T(e.GetPosition(this).X));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();
}
