using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.App.Controls;

/// <summary>
/// The multitrack timeline: a single custom-drawn, virtualized surface (only visible clips are drawn).
/// All edits go through <see cref="EditorSession.History"/>: a drag is ONE transaction (Begin on mouse down,
/// live updates while dragging, Commit on mouse up, Esc cancels) — never one undo step per mouse move.
/// </summary>
public sealed class TimelineView : FrameworkElement
{
    public const double HeaderWidth = 210;
    public const double RulerHeight = 42;
    private const double EdgeGrab = 7;

    private EditorSession _s = null!;
    private AssetService _assets = null!;

    // View state
    private double _pps = 40;          // pixels per second
    private long _scrollT;             // flicks at the left edge of the lanes
    private double _scrollY;

    // Brushes
    private readonly Brush _bg0 = Palette.B("C.Bg0"), _bg1 = Palette.B("C.Bg1"), _bg2 = Palette.B("C.Bg2"), _bg3 = Palette.B("C.Bg3");
    private readonly Brush _text = Palette.B("C.Text"), _dim = Palette.B("C.TextDim"), _faint = Palette.B("C.TextFaint");
    private readonly Brush _accent = Palette.B("C.Accent"), _bad = Palette.B("C.Bad"), _warn = Palette.B("C.Warn");
    private readonly Pen _zigzagPen = Palette.P(Palette.B("C.Warn"), 1.3);
    private readonly Pen _loopPen = Palette.P(Palette.B(Colors.White, 0.35), 1);
    private readonly Pen _border, _tick, _tickMinor, _selPen, _white1, _fadePen, _levelPen, _snapPen;

    public TimelineView()
    {
        _border = Palette.P(Palette.B("C.Border"), 1);
        _tick = Palette.P(_dim, 1);
        _tickMinor = Palette.P(_faint, 1);
        _selPen = Palette.P(Brushes.White, 1.6);
        _white1 = Palette.P(Palette.B(Colors.White, 0.85), 1);
        _fadePen = Palette.P(Palette.B(Colors.White, 0.9), 1.2);
        _levelPen = Palette.P(Palette.B(Color.FromRgb(255, 214, 102), 0.9), 1.2);
        _snapPen = Palette.P(Palette.B(Color.FromRgb(255, 214, 102)), 1);
        Focusable = true;
        AllowDrop = true;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
    }

    public void Attach(EditorSession s, AssetService assets)
    {
        _s = s;
        _assets = assets;
        s.ProjectChanged += InvalidateVisual;
        s.SelectionChanged += InvalidateVisual;
        assets.Updated += InvalidateVisual;
    }

    /// <summary>Fired when scroll/zoom changes so the scrollbars and playhead layer can follow.</summary>
    public event Action? ViewChanged;
    public event Action<Clip?, Track?, Point>? ContextRequested;
    public event Action<IDataObject, long, Track?>? DropRequested;
    public event Action<Marker>? MarkerEditRequested;

    public long SnapLine { get; private set; } = -1;

    // ------------------------------------------------------------------ coordinates
    public double PixelsPerSecond => _pps;
    public long ScrollTime => _scrollT;
    public double ScrollY => _scrollY;
    public double LaneWidth => Math.Max(1, ActualWidth - HeaderWidth);
    public long VisibleDuration => (long)(LaneWidth / _pps * Flicks.PerSecond);

    public double X(long t) => HeaderWidth + (t - _scrollT) / (double)Flicks.PerSecond * _pps;
    public long TimeAt(double x) => _scrollT + (long)((x - HeaderWidth) / _pps * Flicks.PerSecond);

    public void SetScroll(long t, double? y = null)
    {
        _scrollT = Math.Max(0, t);
        if (y != null) _scrollY = Math.Clamp(y.Value, 0, Math.Max(0, ContentHeight - (ActualHeight - RulerHeight)));
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void ZoomAround(double x, double factor)
    {
        long anchor = TimeAt(x);
        _pps = Math.Clamp(_pps * factor, 0.5, 6000);
        _scrollT = Math.Max(0, anchor - (long)((x - HeaderWidth) / _pps * Flicks.PerSecond));
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void ZoomToFit()
    {
        long dur = Math.Max(_s.Sequence.Duration, Flicks.PerSecond * 10);
        _pps = Math.Clamp(LaneWidth * 0.96 / Flicks.ToSeconds(dur), 0.5, 6000);
        _scrollT = 0;
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    /// <summary>Keeps the playhead visible during playback (page-style follow).</summary>
    public void EnsureVisible(long t)
    {
        double x = X(t);
        if (x < HeaderWidth || x > ActualWidth - 20) SetScroll(t - VisibleDuration / 10);
    }

    public double ContentHeight => _s.Sequence.Tracks.Sum(t => t.Height);

    /// <summary>Track rows as drawn (for overlay layers).</summary>
    public IEnumerable<(Track Track, double Top, double Height)> TrackRows => Rows();

    /// <summary>Live level per audio track (peak, linear) while playing; null when silent/stopped. Drawn by <see cref="TrackLevelsLayer"/>.</summary>
    public Func<Guid, float>? TrackLevels { get; private set; }
    public event Action? TrackLevelsChanged;
    public void SetTrackLevels(Func<Guid, float>? levels)
    {
        if (levels == null && TrackLevels == null) return;
        TrackLevels = levels;
        TrackLevelsChanged?.Invoke();
    }

    private IEnumerable<(Track Track, double Top, double Height)> Rows()
    {
        double y = RulerHeight - _scrollY;
        foreach (var t in _s.Sequence.Tracks)
        {
            yield return (t, y, t.Height);
            y += t.Height;
        }
    }

    private (Track Track, double Top, double Height)? RowAt(double y)
    {
        foreach (var r in Rows())
            if (y >= r.Top && y < r.Top + r.Height) return r;
        return null;
    }

    private Rect ClipRect(Clip c, double top, double height) =>
        new(X(c.Start), top + 2, Math.Max(2, (c.Duration / (double)Flicks.PerSecond) * _pps), height - 4);

    // ------------------------------------------------------------------ rendering
    protected override void OnRender(DrawingContext dc)
    {
        if (_s == null) return;
        double w = ActualWidth, h = ActualHeight;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        dc.DrawRectangle(_bg0, null, new Rect(0, 0, w, h));

        // Lanes + clips (clipped below the ruler)
        dc.PushClip(new RectangleGeometry(new Rect(0, RulerHeight, w, Math.Max(0, h - RulerHeight))));
        long visFrom = TimeAt(HeaderWidth), visTo = TimeAt(w);
        int i = 0;
        foreach (var (track, top, height) in Rows())
        {
            if (top > h || top + height < RulerHeight) { i++; continue; }
            var laneRect = new Rect(HeaderWidth, top, Math.Max(0, w - HeaderWidth), height);
            dc.DrawRectangle(i % 2 == 0 ? _bg1 : _bg0, null, laneRect);
            dc.DrawLine(_border, new Point(HeaderWidth, top + height - 0.5), new Point(w, top + height - 0.5));
            dc.PushClip(new RectangleGeometry(laneRect));
            foreach (var c in track.ClipsInRange(visFrom, visTo))
                DrawClip(dc, track, c, top, height, dpi);
            DrawCrossfades(dc, track, top, height, visFrom, visTo);
            dc.Pop();
            DrawHeader(dc, track, top, height, dpi);
            i++;
        }
        // Region/loop shading over lanes
        var seq = _s.Sequence;
        if (seq.LoopStart is long ls && seq.LoopEnd is long le && le > ls)
            dc.DrawRectangle(Palette.B(Palette.C("C.Accent"), 0.07), null, new Rect(X(ls), RulerHeight, Math.Max(0, X(le) - X(ls)), h));
        foreach (var m in seq.Markers)
        {
            double mx = X(m.Position);
            if (mx >= HeaderWidth && mx <= w) dc.DrawLine(Palette.P(Palette.B(Palette.Parse(m.Color, Colors.Violet), 0.35), 1), new Point(mx, RulerHeight), new Point(mx, h));
        }
        if (_drag == DragMode.Marquee)
            dc.DrawRectangle(Palette.B(Palette.C("C.Accent"), 0.15), Palette.P(_accent, 1), new Rect(_downPos, _lastPos));
        dc.Pop();

        DrawRuler(dc, w, dpi);
        // Header column separator
        dc.DrawLine(_border, new Point(HeaderWidth - 0.5, 0), new Point(HeaderWidth - 0.5, h));
        if (seq.Tracks.Count == 0)
            dc.DrawText(Text("No tracks — use Timeline › Add Video Track", 13, _dim, dpi), new Point(HeaderWidth + 20, RulerHeight + 20));
        else if (!seq.AllClips.Any())
            dc.DrawText(Text("Drag media here from the Media panel or Windows Explorer", 13, _faint, dpi), new Point(HeaderWidth + 24, RulerHeight + 24));
    }

    private FormattedText Text(string s, double size, Brush b, double dpi, Typeface? tf = null) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, tf ?? Palette.Ui, size, b, dpi);

    private void DrawHeader(DrawingContext dc, Track t, double top, double height, double dpi)
    {
        bool selected = _s.SelectedTrackId == t.Id;
        dc.DrawRectangle(selected ? _bg3 : _bg2, null, new Rect(0, top, HeaderWidth, height));
        dc.DrawRectangle(Palette.B(Palette.Parse(t.Color, Colors.SlateBlue)), null, new Rect(0, top + 1, 3, height - 2));
        dc.DrawLine(_border, new Point(0, top + height - 0.5), new Point(HeaderWidth, top + height - 0.5));
        double cy = top + Math.Min(height, 40) / 2;
        // lock, eye/speaker icons
        dc.DrawText(Text(t.Locked ? "\uE72E" : "\uE785", 12, t.Locked ? _warn : _faint, dpi, Palette.Icons), new Point(12, cy - 8));
        string eye = t.Kind == TrackKind.Video ? (t.Hidden ? "\uED1A" : "\uE7B3") : "\uE767";
        dc.DrawText(Text(eye, 12, t.Hidden ? _faint : _dim, dpi, Palette.Icons), new Point(32, cy - 8));
        int index = t.Kind == TrackKind.Video
            ? _s.Sequence.VideoTracks.Count() - _s.Sequence.VideoTracks.ToList().IndexOf(t)
            : _s.Sequence.AudioTracks.ToList().IndexOf(t) + 1;
        string label = (t.Kind == TrackKind.Video ? "V" : "A") + index;
        dc.DrawText(Text(label, 12, _text, dpi, Palette.UiSemi), new Point(56, cy - 9));
        var name = Text(t.Name, 12, _text, dpi);
        name.MaxTextWidth = 80;
        name.MaxLineCount = 1;
        name.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(name, new Point(84, cy - 9));
        // M / S buttons
        DrawToggle(dc, "M", t.Muted, new Rect(HeaderWidth - 54, cy - 10, 22, 20), _warn, dpi);
        DrawToggle(dc, "S", t.Solo, new Rect(HeaderWidth - 28, cy - 10, 22, 20), _accent, dpi);
    }

    private void DrawToggle(DrawingContext dc, string s, bool on, Rect r, Brush onBrush, double dpi)
    {
        dc.DrawRoundedRectangle(on ? onBrush : _bg3, null, r, 4, 4);
        var ft = Text(s, 11, on ? Brushes.Black : _dim, dpi, Palette.UiSemi);
        dc.DrawText(ft, new Point(r.X + (r.Width - ft.Width) / 2, r.Y + (r.Height - ft.Height) / 2));
    }

    private void DrawClip(DrawingContext dc, Track track, Clip c, double top, double height, double dpi)
    {
        var r = ClipRect(c, top, height);
        bool sel = _s.SelectedClipIds.Contains(c.Id);
        var media = _s.Project.FindMedia(c.MediaId);
        bool missing = c.Kind == ClipKind.Media && (media == null || media.IsMissing);
        Color baseColor = c.Kind switch
        {
            ClipKind.Title => Color.FromRgb(0x6E, 0x4F, 0xD8),
            ClipKind.SolidColor => Palette.Parse(c.SolidColor, Colors.Gray),
            _ => track.Kind == TrackKind.Audio ? Color.FromRgb(0x23, 0x7A, 0x52) : Color.FromRgb(0x3A, 0x4E, 0x9A),
        };
        if (c.Color != null) baseColor = Palette.Parse(c.Color, baseColor);
        if (missing) baseColor = Color.FromRgb(0x7A, 0x2E, 0x2E);
        var fill = Palette.B(baseColor, sel ? 0.95 : 0.72);
        dc.DrawRoundedRectangle(fill, sel ? _selPen : Palette.P(Palette.B(baseColor, 1), 1), r, 4, 4);

        dc.PushClip(new RectangleGeometry(r, 4, 4));
        double contentTop = r.Top + 18;
        double contentH = Math.Max(0, r.Height - 18);

        // Thumbnails (video) or waveform (audio)
        if (media != null && !missing && track.Kind == TrackKind.Video && media.HasVideo && contentH > 12)
        {
            // The picture's own shape (a portrait clip on a 16:9 timeline stays portrait, not squashed).
            double aspect = media.Width > 0 && media.Height > 0 ? media.Width / (double)media.Height : 16 / 9.0;
            double thumbH = contentH, thumbW = thumbH * Math.Clamp(aspect, 0.3, 4);
            double startX = Math.Max(r.Left, HeaderWidth - thumbW);
            double step = Math.Max(thumbW * 3, 160);
            for (double x = r.Left; x < r.Right && x < ActualWidth; x += step)
            {
                if (x + thumbW < HeaderWidth) continue;
                long st = c.SourceTimeAt(Math.Clamp(TimeAt(x), c.Start, c.End - 1), media.Duration);
                var bmp = _assets.Thumbnail(media, st);
                if (bmp != null) dc.DrawImage(bmp, new Rect(x, contentTop, Math.Min(thumbW, r.Right - x), thumbH));
                if (r.Width < step) break;
            }
        }
        else if (media != null && !missing && track.Kind == TrackKind.Audio && media.HasAudio && contentH > 6)
        {
            DrawWaveform(dc, c, media, new Rect(r.Left, contentTop, r.Width, contentH));
        }
        else if (c.Kind == ClipKind.Title && contentH > 10)
        {
            var tt = Text("\uE8D2  " + (c.Title?.Text.Replace('\n', ' ') ?? ""), 11, _dim, dpi);
            tt.MaxLineCount = 1;
            dc.DrawText(tt, new Point(Math.Max(r.Left, HeaderWidth) + 6, contentTop + 2));
        }

        // Title bar: name + badges
        dc.DrawRectangle(Palette.B(Colors.Black, 0.22), null, new Rect(r.Left, r.Top, r.Width, 17));
        string icon = c.Kind == ClipKind.Title ? "\uE8D2" : track.Kind == TrackKind.Audio ? "\uE8D6" : media?.Kind == MediaKind.Image ? "\uE91B" : "\uE714";
        double tx = Math.Max(r.Left, HeaderWidth) + 5;
        dc.DrawText(Text(icon, 10, _text, dpi, Palette.Icons), new Point(tx, r.Top + 3));
        string label = c.Name + (missing ? "  (MISSING)" : "") + (c.Reverse ? "  ◀" : "");

        // Badges on the right of the title bar: speed (Vegas-style %) and fx.
        double badgeRight = r.Right - 4;
        bool speedChanged = Math.Abs(c.Speed - 1) > 1e-6;
        bool stretching = _drag == DragMode.Stretch && c.Id == _dragClipId;
        if (speedChanged || stretching)
        {
            string pct = (c.Speed * 100).ToString(c.Speed * 100 % 1 < 0.05 || c.Speed * 100 % 1 > 0.95 ? "0" : "0.#", CultureInfo.InvariantCulture) + "%";
            var st = Text(pct, stretching ? 12 : 10.5, Brushes.Black, dpi, Palette.UiSemi);
            var pill = new Rect(badgeRight - st.Width - 10, r.Top + 2, st.Width + 10, 13);
            if (stretching) pill = new Rect(badgeRight - st.Width - 12, r.Top + 1, st.Width + 12, 15);
            if (pill.Left > Math.Max(r.Left, HeaderWidth) + 30)
            {
                dc.DrawRoundedRectangle(_warn, null, pill, 3, 3);
                dc.DrawText(st, new Point(pill.Left + (pill.Width - st.Width) / 2, pill.Top + (pill.Height - st.Height) / 2));
                badgeRight = pill.Left - 4;
            }
        }
        if (c.Params.Any(p => p.Value.IsAnimated || Math.Abs(p.Value.Value - ParamIds.DefaultOf(p.Key)) > 1e-9) && r.Width > 60)
        {
            dc.DrawText(Text("fx", 11, _text, dpi, Palette.UiSemi), new Point(badgeRight - 14, r.Top + 1.5));
            badgeRight -= 18;
        }
        // Chain badge: this clip belongs to a group (moves with its partners). Faint while grouping is ignored.
        if (c.LinkGroup != null && r.Width > 60)
        {
            dc.DrawText(Text("\uE71B", 11, _s.GroupingEnabled ? _text : _faint, dpi, Palette.Icons), new Point(badgeRight - 13, r.Top + 3));
            badgeRight -= 17;
        }
        var name = Text(label, 11, missing ? Brushes.White : _text, dpi, Palette.UiSemi);
        name.MaxTextWidth = Math.Max(1, badgeRight - tx - 18);
        name.MaxLineCount = 1;
        name.Trimming = TextTrimming.CharacterEllipsis;
        dc.DrawText(name, new Point(tx + 16, r.Top + 1.5));

        // Vegas-style zigzag along the bottom of the title bar marks a changed playback rate.
        if (speedChanged)
        {
            double x0 = Math.Max(r.Left, HeaderWidth), x1 = Math.Min(r.Right, ActualWidth);
            if (x1 > x0 + 4)
            {
                var zz = new StreamGeometry();
                using (var ctx = zz.Open())
                {
                    double y = r.Top + 18.5, amp = 2.2, step = 4;
                    ctx.BeginFigure(new Point(x0, y), false, false);
                    var pts = new List<Point>();
                    int k = 0;
                    for (double x = x0 + step; x <= x1; x += step, k++) pts.Add(new Point(x, y + (k % 2 == 0 ? -amp : amp)));
                    ctx.PolyLineTo(pts, true, true);
                }
                zz.Freeze();
                dc.DrawGeometry(null, _zigzagPen, zz);
            }
        }

        // Level line (opacity for video, gain for audio)
        if (r.Height > 30) DrawLevelLine(dc, track, c, r);

        // Loop notches: where the media wraps back to its start (Vegas style).
        if (media != null && media.Kind != MediaKind.Image)
        {
            foreach (var lt in c.LoopPoints(media.Duration))
            {
                double lx = X(lt);
                if (lx < Math.Max(r.Left, HeaderWidth) || lx > Math.Min(r.Right, ActualWidth)) continue;
                var notch = new StreamGeometry();
                using (var ctx = notch.Open())
                {
                    ctx.BeginFigure(new Point(lx - 4, r.Top), true, true);
                    ctx.PolyLineTo([new Point(lx + 4, r.Top), new Point(lx, r.Top + 6)], true, false);
                    ctx.BeginFigure(new Point(lx - 4, r.Bottom), true, true);
                    ctx.PolyLineTo([new Point(lx + 4, r.Bottom), new Point(lx, r.Bottom - 6)], true, false);
                }
                notch.Freeze();
                dc.DrawGeometry(Brushes.White, null, notch);
                dc.DrawLine(_loopPen, new Point(lx, r.Top + 6), new Point(lx, r.Bottom - 6));
            }
        }

        // Keyframe diamonds
        var keyTimes = c.Params.Values.SelectMany(v => v.Keyframes).Select(k => k.Time).Distinct();
        foreach (var kt in keyTimes)
        {
            double kx = X(c.Start + kt);
            if (kx < r.Left || kx > r.Right) continue;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                double ky = r.Bottom - 6;
                ctx.BeginFigure(new Point(kx, ky - 4), true, true);
                ctx.PolyLineTo([new Point(kx + 4, ky), new Point(kx, ky + 4), new Point(kx - 4, ky)], true, false);
            }
            dc.DrawGeometry(Brushes.White, Palette.P(Brushes.Black, 0.8), g);
        }

        // Fades (use the effective envelope incl. crossfades so what you see is what you render)
        var env = ClipTiming.GetEnvelope(track, c);
        bool audio = track.Kind == TrackKind.Audio;
        DrawFade(dc, r, (env.FadeIn / (double)Flicks.PerSecond) * _pps, true, audio ? ClipTiming.AudioInCurve(c, env) : ClipTiming.VideoInCurve(c, env));
        long fadeOutLen = track.Kind == TrackKind.Video && env.CrossfadeOut ? c.FadeOut : env.FadeOut;
        DrawFade(dc, r, (fadeOutLen / (double)Flicks.PerSecond) * _pps, false, audio ? ClipTiming.AudioOutCurve(c, env) : ClipTiming.VideoOutCurve(c));
        dc.Pop();
    }

    private void DrawFade(DrawingContext dc, Rect r, double px, bool isIn, FadeCurve curve)
    {
        // Handle (always visible, small triangle at top corner)
        double hx = isIn ? r.Left + px : r.Right - px;
        var handle = new StreamGeometry();
        using (var ctx = handle.Open())
        {
            ctx.BeginFigure(new Point(hx - 5, r.Top), true, true);
            ctx.PolyLineTo([new Point(hx + 5, r.Top), new Point(hx, r.Top + 6)], true, false);
        }
        dc.DrawGeometry(Palette.B(Colors.White, 0.8), null, handle);
        if (px < 1) return;
        // The fade's actual shape (Vegas draws it too): the gain curve across the fade, shaded above it.
        int n = Math.Clamp((int)(px / 3), 4, 48);
        var line = new List<Point>(n + 1);
        for (int i = 0; i <= n; i++)
        {
            double u = i / (double)n;                                  // progress through the fade, in time order
            double gain = ClipTiming.Shape(curve, isIn ? u : 1 - u);
            double x = isIn ? r.Left + u * px : r.Right - px + u * px;
            line.Add(new Point(x, r.Bottom - gain * r.Height));
        }
        var shade = new StreamGeometry();
        using (var ctx = shade.Open())
        {
            ctx.BeginFigure(new Point(line[0].X, r.Top), true, true);
            ctx.PolyLineTo(line.Concat([new Point(line[^1].X, r.Top)]).ToList(), true, false);
        }
        dc.DrawGeometry(Palette.B(Colors.Black, 0.35), null, shade);
        var stroke = new StreamGeometry();
        using (var ctx = stroke.Open()) { ctx.BeginFigure(line[0], false, false); ctx.PolyLineTo(line.Skip(1).ToList(), true, false); }
        dc.DrawGeometry(null, _fadePen, stroke);
    }

    /// <summary>A small picture of a fade curve (for menus).</summary>
    public static Geometry CurveIcon(FadeCurve curve, bool fadeIn, double w = 22, double h = 14)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            for (int i = 0; i <= 16; i++)
            {
                double u = i / 16.0, gain = ClipTiming.Shape(curve, fadeIn ? u : 1 - u);
                var pt = new Point(u * w, h - gain * h);
                if (i == 0) ctx.BeginFigure(pt, false, false); else ctx.LineTo(pt, true, false);
            }
        }
        g.Freeze();
        return g;
    }

    /// <summary>The names fade curves go by in the menus.</summary>
    public static string CurveLabel(FadeCurve c) => c switch
    {
        FadeCurve.Linear => "Linear", FadeCurve.Smooth => "Smooth (S-curve)", FadeCurve.EqualPower => "Equal power (crossfades)",
        FadeCurve.Fast => "Fast", FadeCurve.Slow => "Slow", FadeCurve.Sharp => "Sharp", _ => c.ToString(),
    };

    private double LevelFraction(Track track, Clip c)
    {
        if (track.Kind == TrackKind.Video) return c.Param(ParamIds.Opacity, c.Start) / 100.0;
        double gain = TimelineEvaluator.DbToGain(c.Param(ParamIds.Volume, c.Start));
        return Math.Clamp(gain / 2.0, 0, 1);    // top of clip = +6 dB, middle = 0 dB (unity)
    }

    private double LevelY(Track track, Clip c, Rect r) => r.Top + 18 + (1 - LevelFraction(track, c)) * (r.Height - 22);

    private void DrawLevelLine(DrawingContext dc, Track track, Clip c, Rect r)
    {
        string id = track.Kind == TrackKind.Video ? ParamIds.Opacity : ParamIds.Volume;
        if (c.Params.TryGetValue(id, out var v) && v.IsAnimated)
        {
            // Envelope: sample the keyframed value across the visible width.
            var pts = new List<Point>();
            double x0 = Math.Max(r.Left, HeaderWidth), x1 = Math.Min(r.Right, ActualWidth);
            for (double x = x0; x <= x1; x += 3)
            {
                long t = Math.Clamp(TimeAt(x), c.Start, c.End);
                double val = v.Evaluate(t - c.Start);
                double f = track.Kind == TrackKind.Video ? val / 100 : Math.Clamp(TimelineEvaluator.DbToGain(val) / 2, 0, 1);
                pts.Add(new Point(x, r.Top + 18 + (1 - f) * (r.Height - 22)));
            }
            if (pts.Count > 1)
            {
                var g = new StreamGeometry();
                using (var ctx = g.Open()) { ctx.BeginFigure(pts[0], false, false); ctx.PolyLineTo(pts.Skip(1).ToList(), true, false); }
                dc.DrawGeometry(null, _levelPen, g);
            }
            return;
        }
        double y = LevelY(track, c, r);
        bool isDefault = track.Kind == TrackKind.Video ? Math.Abs(LevelFraction(track, c) - 1) < 1e-6 : Math.Abs(c.Param(ParamIds.Volume, c.Start)) < 1e-6;
        if (!isDefault || _s.SelectedClipIds.Contains(c.Id))
            dc.DrawLine(isDefault ? Palette.P(Palette.B(Colors.White, 0.25), 1) : _levelPen, new Point(r.Left + 2, y), new Point(r.Right - 2, y));
    }

    private void DrawWaveform(DrawingContext dc, Clip c, MediaAsset m, Rect r)
    {
        var peaks = _assets.Waveform(m, c.AudioStream);
        if (peaks == null || peaks.Length == 0) return;
        double x0 = Math.Max(r.Left, HeaderWidth), x1 = Math.Min(r.Right, ActualWidth);
        if (x1 <= x0) return;
        double mid = r.Top + r.Height / 2, half = r.Height / 2 - 1;
        double gain = Math.Min(2, TimelineEvaluator.DbToGain(c.Param(ParamIds.Volume, c.Start)));
        var top = new List<Point>();
        const double step = 2;
        for (double x = x0; x <= x1; x += step)
        {
            long ta = Math.Clamp(TimeAt(x), c.Start, c.End - 1), tb = Math.Clamp(TimeAt(x + step), c.Start, c.End - 1);
            long sa = c.SourceTimeAt(ta, m.Duration), sb = c.SourceTimeAt(tb, m.Duration);
            if (sa > sb) (sa, sb) = (sb, sa);
            int ia = (int)(sa * MediaCachePeaks / Flicks.PerSecond), ib = (int)(sb * MediaCachePeaks / Flicks.PerSecond);
            float peak = 0;
            for (int k = Math.Max(0, ia); k <= Math.Min(peaks.Length - 1, Math.Max(ia, ib)); k++) peak = Math.Max(peak, peaks[k]);
            top.Add(new Point(x, mid - Math.Min(1, peak * 1.6 * gain) * half));
        }
        if (top.Count < 2) return;
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(top[0], true, true);
            ctx.PolyLineTo(top.Skip(1).ToList(), true, false);
            for (int k = top.Count - 1; k >= 0; k--) ctx.LineTo(new Point(top[k].X, 2 * mid - top[k].Y), true, false);
        }
        g.Freeze();
        dc.DrawGeometry(Palette.B(Color.FromRgb(0x8C, 0xF5, 0xB8), 0.85), null, g);
    }

    private const int MediaCachePeaks = BadCut.Media.MediaCache.PeaksPerSecond;

    private void DrawCrossfades(DrawingContext dc, Track track, double top, double height, long from, long to)
    {
        var clips = track.Clips;
        for (int a = 0; a < clips.Count; a++)
            for (int b = a + 1; b < clips.Count && clips[b].Start < clips[a].End; b++)
            {
                long s = clips[b].Start, e = Math.Min(clips[a].End, clips[b].End);
                if (e <= from || s >= to) continue;
                double x0 = X(s), x1 = X(e), y0 = top + 20, y1 = top + height - 4;
                dc.DrawLine(_white1, new Point(x0, y0), new Point(x1, y1));
                dc.DrawLine(_white1, new Point(x0, y1), new Point(x1, y0));
            }
    }

    private void DrawRuler(DrawingContext dc, double w, double dpi)
    {
        dc.DrawRectangle(_bg1, null, new Rect(0, 0, w, RulerHeight));
        dc.DrawLine(_border, new Point(0, RulerHeight - 0.5), new Point(w, RulerHeight - 0.5));

        dc.PushClip(new RectangleGeometry(new Rect(HeaderWidth, 0, Math.Max(0, w - HeaderWidth), RulerHeight)));
        double fps = _s.Fps.ToDouble();
        double[] steps = [1 / fps, 2 / fps, 5 / fps, 10 / fps, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 1200, 3600];
        double major = steps.FirstOrDefault(s => s * _pps >= 95, 3600);
        int minorDiv = major >= 1 && major % 5 == 0 ? 5 : 4;
        double minor = major / minorDiv;
        double startSec = Flicks.ToSeconds(_scrollT);
        double first = Math.Floor(startSec / minor) * minor;
        double endSec = startSec + (w - HeaderWidth) / _pps;
        for (double t = first; t <= endSec + minor; t += minor)
        {
            double x = HeaderWidth + (t - startSec) * _pps;
            bool isMajor = Math.Abs(t / major - Math.Round(t / major)) < 1e-6;
            dc.DrawLine(isMajor ? _tick : _tickMinor, new Point(x, isMajor ? RulerHeight - 14 : RulerHeight - 6), new Point(x, RulerHeight));
            if (isMajor)
                dc.DrawText(Text(Timecode.Format(Flicks.FromSeconds(t), _s.Fps), 10.5, _dim, dpi), new Point(x + 3, RulerHeight - 27));
        }
        var seq = _s.Sequence;
        dc.DrawRectangle(Palette.B(Colors.White, 0.04), null, new Rect(HeaderWidth, 0, Math.Max(0, w - HeaderWidth), LoopBarHeight));
        if (seq.LoopStart is long ls && seq.LoopEnd is long le && le > ls)
        {
            double x0 = X(ls), x1 = X(le);
            dc.DrawRectangle(Palette.B(Palette.C("C.Accent"), 0.55), null, new Rect(x0, 0, Math.Max(1, x1 - x0), LoopBarHeight));
            dc.DrawRectangle(_accent, null, new Rect(x0 - 1, 0, 3, LoopBarHeight));              // grab the ends to resize
            dc.DrawRectangle(_accent, null, new Rect(x1 - 2, 0, 3, LoopBarHeight));
        }
        foreach (var r in seq.Regions)
            dc.DrawRectangle(Palette.B(Colors.SkyBlue, 0.25), null, new Rect(X(r.Start), LoopBarHeight, Math.Max(1, X(r.End) - X(r.Start)), 4));
        foreach (var m in seq.Markers)
        {
            double mx = X(m.Position);
            var brush = Palette.B(Palette.Parse(m.Color, Colors.Violet));
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(mx - 5, 2), true, true);
                ctx.PolyLineTo([new Point(mx + 5, 2), new Point(mx + 5, 9), new Point(mx, 13), new Point(mx - 5, 9)], true, false);
            }
            dc.DrawGeometry(brush, null, g);
            dc.DrawText(Text(m.Name, 10.5, _text, dpi), new Point(mx + 8, 1));
        }
        dc.Pop();
    }

    // ------------------------------------------------------------------ interaction
    private enum DragMode { None, Pan, Scrub, LoopSelect, LoopStartEdge, LoopEndEdge, LoopMove, Move, TrimStart, TrimEnd, Stretch, Roll, Slip, Slide, FadeIn, FadeOut, Level, Marquee, TrackHeight }

    private DragMode _drag;
    private long _loopDownStart, _loopDownEnd;

    /// <summary>The time selection bar along the top of the ruler (Vegas's loop bar): drag in it to select a range,
    /// drag its ends to resize, drag inside to move it.</summary>
    public const double LoopBarHeight = 10;
    private Point _downPos, _lastPos;
    private Guid _dragClipId;
    private Guid _dragTrackId;
    private bool _moved;
    private Dictionary<Guid, (long Start, Guid TrackId, long SourceIn)> _orig = [];
    private Dictionary<Guid, long> _followers = [];
    private List<long> _snapCandidates = [];
    private long _origEdge;
    private Guid _rollPartner;
    private long _slideApplied;

    private Clip? FindClip(Guid id) => _s.Sequence.FindClip(id);

    private (Clip Clip, Track Track, Rect Rect)? HitClip(Point p)
    {
        if (p.X < HeaderWidth || p.Y < RulerHeight) return null;
        var row = RowAt(p.Y);
        if (row == null) return null;
        var (track, top, height) = row.Value;
        // Prefer the later clip in an overlap (it's drawn on top).
        foreach (var c in track.Clips.AsEnumerable().Reverse())
        {
            var r = ClipRect(c, top, height);
            if (r.Contains(p)) return (c, track, r);
        }
        return null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            SetScroll(_scrollT, _scrollY - e.Delta * 0.5);
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            SetScroll(_scrollT - (long)(e.Delta / _pps * Flicks.PerSecond * 0.5));
        else
            ZoomAround(Math.Max(pos.X, HeaderWidth), e.Delta > 0 ? 1.18 : 1 / 1.18);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ middle-mouse panning
    private long _panStartScroll;
    private double _panStartScrollY;

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle || _drag != DragMode.None) return;
        Focus();
        _drag = DragMode.Pan;
        _downPos = e.GetPosition(this);
        _panStartScroll = _scrollT;
        _panStartScrollY = _scrollY;
        Cursor = Cursors.ScrollAll;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Middle || _drag != DragMode.Pan) return;
        _drag = DragMode.None;
        if (IsMouseCaptured) ReleaseMouseCapture();
        UpdateCursor(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        var hit = HitClip(p);
        if (hit != null && !_s.SelectedClipIds.Contains(hit.Value.Clip.Id)) _s.Select([hit.Value.Clip]);
        ContextRequested?.Invoke(hit?.Clip, hit?.Track ?? RowAt(p.Y)?.Track, p);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        _downPos = _lastPos = p;
        _moved = false;
        var mods = Keyboard.Modifiers;

        // Ruler: scrub (Shift = define loop region). Double-click a marker to rename it.
        if (p.Y < RulerHeight)
        {
            if (p.X < HeaderWidth) return;
            if (e.ClickCount == 2)
            {
                var mk = _s.Sequence.Markers.FirstOrDefault(m => Math.Abs(X(m.Position) - p.X) < 7);
                if (mk != null) { MarkerEditRequested?.Invoke(mk); return; }
            }
            if (p.Y < LoopBarHeight && !mods.HasFlag(ModifierKeys.Shift))
            {
                var sq = _s.Sequence;
                bool has = sq.LoopStart is long a0 && sq.LoopEnd is long b0 && b0 > a0;
                _loopDownStart = sq.LoopStart ?? 0; _loopDownEnd = sq.LoopEnd ?? 0;
                _drag = !has ? DragMode.LoopSelect
                    : Math.Abs(p.X - X(_loopDownStart)) <= 6 ? DragMode.LoopStartEdge
                    : Math.Abs(p.X - X(_loopDownEnd)) <= 6 ? DragMode.LoopEndEdge
                    : p.X > X(_loopDownStart) && p.X < X(_loopDownEnd) ? DragMode.LoopMove
                    : DragMode.LoopSelect;
                _s.History.Begin("Time selection");
                CaptureMouse();
                return;
            }
            _drag = mods.HasFlag(ModifierKeys.Shift) ? DragMode.LoopSelect : DragMode.Scrub;
            if (_drag == DragMode.Scrub) _s.Playhead = SnapTime(TimeAt(p.X), playhead: false);
            else _s.History.Begin("Set loop region");      // the loop range is saved in the project, so it is undoable
            CaptureMouse();
            return;
        }

        // Track header: buttons and resize.
        if (p.X < HeaderWidth)
        {
            var row = RowAt(p.Y);
            if (row == null) return;
            var (t, top, height) = row.Value;
            if (p.Y > top + height - 5) { _drag = DragMode.TrackHeight; _dragTrackId = t.Id; _s.History.Begin("Track height"); CaptureMouse(); return; }
            double cy = top + Math.Min(height, 40) / 2;
            bool inRowCenter = Math.Abs(p.Y - cy) < 11;
            if (inRowCenter && p.X >= 6 && p.X < 26) { _s.Execute(t.Locked ? "Unlock track" : "Lock track", pr => Track(pr, t.Id).Locked ^= true); return; }
            if (inRowCenter && p.X >= 26 && p.X < 48 && t.Kind == TrackKind.Video) { _s.Execute(t.Hidden ? "Show track" : "Hide track", pr => Track(pr, t.Id).Hidden ^= true); return; }
            if (inRowCenter && p.X >= HeaderWidth - 54 && p.X < HeaderWidth - 32) { _s.Execute(t.Muted ? "Unmute track" : "Mute track", pr => Track(pr, t.Id).Muted ^= true); return; }
            if (inRowCenter && p.X >= HeaderWidth - 28 && p.X < HeaderWidth - 6) { _s.Execute(t.Solo ? "Unsolo track" : "Solo track", pr => Track(pr, t.Id).Solo ^= true); return; }
            _s.SelectTrack(t);
            return;
        }

        var hit = HitClip(p);
        if (hit == null)
        {
            _drag = DragMode.Marquee;
            if (!mods.HasFlag(ModifierKeys.Control)) _s.ClearSelection();
            CaptureMouse();
            return;
        }

        var (clip, track, r) = hit.Value;
        if (e.ClickCount == 2 && mods == ModifierKeys.None)
        {
            // Vegas: double-click an event = time selection over it (loop it with Q, render it as "Selection").
            long a = clip.Start, b = clip.End;
            _s.Execute("Select clip time", pr => { pr.ActiveSequence.LoopStart = a; pr.ActiveSequence.LoopEnd = b; });
            return;
        }
        _dragClipId = clip.Id;
        if (track.Locked) { _s.Select([clip]); return; }

        var env = ClipTiming.GetEnvelope(track, clip);
        double fadeInX = r.Left + env.FadeIn / (double)Flicks.PerSecond * _pps;
        double fadeOutX = r.Right - clip.FadeOut / (double)Flicks.PerSecond * _pps;
        bool topZone = p.Y < r.Top + 9;

        DragMode mode;
        if (topZone && Math.Abs(p.X - fadeInX) < 7) mode = DragMode.FadeIn;
        else if (topZone && Math.Abs(p.X - fadeOutX) < 7) mode = DragMode.FadeOut;
        else if (p.X < r.Left + EdgeGrab) mode = mods.HasFlag(ModifierKeys.Shift) && Neighbor(track, clip, left: true) != null ? DragMode.Roll : DragMode.TrimStart;
        else if (p.X > r.Right - EdgeGrab) mode = mods.HasFlag(ModifierKeys.Control) && EditOps.HasPlaybackRate(_s.Project, clip) ? DragMode.Stretch : mods.HasFlag(ModifierKeys.Shift) && Neighbor(track, clip, left: false) != null ? DragMode.Roll : DragMode.TrimEnd;
        else if (mods == ModifierKeys.Control || mods == ModifierKeys.Shift) mode = DragMode.Move;   // selection clicks, never the level line
        else if (r.Height > 30 && Math.Abs(p.Y - LevelY(track, clip, r)) < 3 && !IsLevelAnimated(track, clip)) mode = DragMode.Level;
        else if (mods == (ModifierKeys.Control | ModifierKeys.Alt)) mode = DragMode.Slide;
        else if (mods == ModifierKeys.Alt) mode = DragMode.Slip;
        else mode = DragMode.Move;

        if (mode == DragMode.Move && mods == ModifierKeys.Control) { _s.Toggle(clip); return; }
        if (mode == DragMode.Move && mods == ModifierKeys.Shift) { _s.Selection.SelectRange(clip); return; }
        List<Clip>? dragSet = null;
        if (mode == DragMode.Move) dragSet = _s.Selection.BeginDrag(clip);
        else if (!_s.SelectedClipIds.Contains(clip.Id)) _s.Select([clip]);

        if (mode == DragMode.Roll)
        {
            var nb = Neighbor(track, clip, left: p.X < r.Left + EdgeGrab)!;
            _rollPartner = nb.Id;
            // Normalise so _dragClipId is always the LEFT clip of the cut.
            if (p.X < r.Left + EdgeGrab) (_dragClipId, _rollPartner) = (nb.Id, clip.Id);
        }

        _drag = mode;
        _s.History.Begin(mode switch
        {
            DragMode.Move => "Move clips", DragMode.TrimStart or DragMode.TrimEnd => "Trim", DragMode.Stretch => "Change speed",
            DragMode.Roll => "Roll edit", DragMode.Slip => "Slip", DragMode.Slide => "Slide", DragMode.FadeIn or DragMode.FadeOut => "Fade",
            DragMode.Level => track.Kind == TrackKind.Video ? "Opacity" : "Clip gain", _ => "Edit",
        });
        var moving = dragSet ?? (_s.GroupingEnabled ? EditOps.WithLinked(_s.Sequence, [clip]) : [clip]);
        if (mode is DragMode.Slide or DragMode.FadeIn or DragMode.FadeOut or DragMode.Level or DragMode.Roll) moving = [clip];
        _orig = moving.ToDictionary(c => c.Id, c => (c.Start, _s.Sequence.FindTrackOf(c)!.Id, c.SourceIn));
        _origEdge = mode == DragMode.TrimStart ? clip.Start : clip.End;
        _slideApplied = 0;
        _followers = [];
        if (mode == DragMode.TrimEnd && _s.RippleEnabled)
        {
            var scope = _s.RippleScope == EditOps.RippleScope.AllTracks ? _s.Sequence.Tracks : moving.Select(c => _s.Sequence.FindTrackOf(c)!).Distinct().ToList();
            foreach (var t in scope.Where(t => !t.Locked))
                foreach (var c in t.Clips.Where(c => c.Start >= _origEdge && !_orig.ContainsKey(c.Id)))
                    _followers[c.Id] = c.Start;
        }
        _snapCandidates = Snapping.Candidates(_s.Sequence, _s.SnapTargets, _s.Playhead, moving.ToHashSet());
        CaptureMouse();
        e.Handled = true;
    }

    private static Track Track(Project p, Guid id) => p.ActiveSequence.FindTrack(id)!;

    private bool IsLevelAnimated(Track t, Clip c) =>
        c.Params.TryGetValue(t.Kind == TrackKind.Video ? ParamIds.Opacity : ParamIds.Volume, out var v) && v.IsAnimated;

    private static Clip? Neighbor(Track t, Clip c, bool left) =>
        left ? t.Clips.FirstOrDefault(o => o != c && o.End == c.Start) : t.Clips.FirstOrDefault(o => o != c && o.Start == c.End);

    private long SnapTime(long t, bool playhead = true)
    {
        var targets = _s.SnapTargets;
        if (!playhead) targets &= ~SnapTargets.Playhead;
        long threshold = (long)(8 / _pps * Flicks.PerSecond);
        var cands = _snapCandidates.Count > 0 ? _snapCandidates : Snapping.Candidates(_s.Sequence, targets, _s.Playhead);
        if (!_s.SnapEnabled) return FrameRates.SnapToFrame(t, _s.Fps);
        var (snapped, hit) = Snapping.Snap(t, cands, threshold, targets, _s.Fps);
        SnapLine = hit ? snapped : -1;
        return snapped;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == DragMode.None)
        {
            UpdateCursor(p);
            return;
        }
        if (_drag == DragMode.Pan)
        {
            if (e.MiddleButton != MouseButtonState.Pressed) { _drag = DragMode.None; if (IsMouseCaptured) ReleaseMouseCapture(); return; }
            // Grab-and-drag: content follows the mouse.
            long panDelta = (long)((p.X - _downPos.X) / _pps * Flicks.PerSecond);
            SetScroll(_panStartScroll - panDelta, _panStartScrollY - (p.Y - _downPos.Y));
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed) { FinishDrag(commit: true); return; }
        if (!_moved && (Math.Abs(p.X - _downPos.X) > 2 || Math.Abs(p.Y - _downPos.Y) > 2)) _moved = true;
        _lastPos = p;
        SnapLine = -1;
        var proj = _s.Project;
        var clip = FindClip(_dragClipId);
        long tMouse = TimeAt(p.X);

        switch (_drag)
        {
            case DragMode.Scrub:
                _s.Playhead = SnapTime(Math.Max(0, tMouse), playhead: false);
                if (p.X > ActualWidth - 10) SetScroll(_scrollT + VisibleDuration / 50);
                return;
            case DragMode.LoopStartEdge:
            case DragMode.LoopEndEdge:
            {
                long fixedEnd = _drag == DragMode.LoopStartEdge ? _loopDownEnd : _loopDownStart, moving = SnapTime(Math.Max(0, tMouse));
                _s.Sequence.LoopStart = Math.Min(fixedEnd, moving);
                _s.Sequence.LoopEnd = Math.Max(fixedEnd, moving);
                _s.History.NotifyLiveChange();
                return;
            }
            case DragMode.LoopMove:
            {
                long len = _loopDownEnd - _loopDownStart;
                long start = SnapTime(Math.Max(0, _loopDownStart + (tMouse - TimeAt(_downPos.X))));
                _s.Sequence.LoopStart = start;
                _s.Sequence.LoopEnd = start + len;
                _s.History.NotifyLiveChange();
                return;
            }
            case DragMode.LoopSelect:
            {
                long a = SnapTime(TimeAt(_downPos.X)), b = SnapTime(tMouse);
                _s.Sequence.LoopStart = Math.Max(0, Math.Min(a, b));
                _s.Sequence.LoopEnd = Math.Max(a, b);
                _s.History.NotifyLiveChange();
                return;
            }
            case DragMode.Marquee:
                InvalidateVisual();
                return;
            case DragMode.TrackHeight:
            {
                var t = _s.Sequence.FindTrack(_dragTrackId);
                var row = Rows().FirstOrDefault(r => r.Track.Id == _dragTrackId);
                if (t != null) t.Height = Math.Clamp(p.Y - row.Top, 28, 240);
                InvalidateVisual();
                ViewChanged?.Invoke();
                return;
            }
        }
        if (clip == null) return;
        var track = _s.Sequence.FindTrackOf(clip)!;
        long dt = tMouse - TimeAt(_downPos.X);

        switch (_drag)
        {
            case DragMode.Move:
                ApplyMove(dt, p);
                break;
            case DragMode.TrimStart:
            {
                long target = SnapTime(_origEdge + dt);
                long edgeBefore = clip.Start;
                foreach (var id in _orig.Keys)
                {
                    var c = FindClip(id);
                    if (c == null || (c.Start != edgeBefore && c.Id != clip.Id)) continue;   // only partners sharing this edge
                    EditOps.TrimStart(proj, c, target);
                }
                break;
            }
            case DragMode.TrimEnd:
            case DragMode.Stretch:
            {
                long target = SnapTime(_origEdge + dt);
                long edgeBefore = clip.End;
                foreach (var id in _orig.Keys)
                {
                    var c = FindClip(id);
                    if (c == null || (c.End != edgeBefore && c.Id != clip.Id)) continue;
                    if (_drag == DragMode.Stretch) EditOps.StretchEnd(proj, c, target); else EditOps.TrimEnd(proj, c, target);
                }
                long delta = clip.End - _origEdge;
                foreach (var (id, start) in _followers) if (FindClip(id) is { } f) f.Start = Math.Max(0, start + delta);
                foreach (var t in _s.Sequence.Tracks) t.SortClips();
                break;
            }
            case DragMode.Roll:
                if (FindClip(_rollPartner) is { } right) EditOps.Roll(proj, clip, right, SnapTime(_origEdge + dt));
                break;
            case DragMode.Slip:
                foreach (var (id, o) in _orig)
                    if (FindClip(id) is { } c) { c.SourceIn = o.SourceIn; EditOps.Slip(proj, c, -(long)(dt * c.Speed)); }
                break;
            case DragMode.Slide:
            {
                long before = clip.Start;
                EditOps.Slide(proj, track, clip, SnapTime(_orig[clip.Id].Start + dt) - clip.Start);
                _slideApplied += clip.Start - before;
                break;
            }
            case DragMode.FadeIn:
                EditOps.SetFadeIn(clip, Math.Max(0, SnapTime(tMouse) - clip.Start));
                break;
            case DragMode.FadeOut:
                EditOps.SetFadeOut(clip, Math.Max(0, clip.End - SnapTime(tMouse)));
                break;
            case DragMode.Level:
            {
                var row = Rows().First(r => r.Track == track);
                var r = ClipRect(clip, row.Top, row.Height);
                double f = Math.Clamp(1 - (p.Y - r.Top - 18) / (r.Height - 22), 0, 1);
                if (track.Kind == TrackKind.Video) clip.GetOrCreateParam(ParamIds.Opacity).Value = Math.Round(f * 100, 1);
                else clip.GetOrCreateParam(ParamIds.Volume).Value = f <= 0.001 ? -96 : Math.Round(20 * Math.Log10(f * 2), 1);
                break;
            }
        }
        _s.History.NotifyLiveChange();
    }

    private void ApplyMove(long dt, Point p)
    {
        var seq = _s.Sequence;
        // Snap the selection's left or right edge — whichever is closer to a target.
        long minStart = _orig.Values.Min(o => o.Start);
        long maxEnd = _orig.Max(kv => kv.Value.Start + (FindClip(kv.Key)?.Duration ?? 0));
        if (_s.SnapEnabled)
        {
            long threshold = (long)(8 / _pps * Flicks.PerSecond);
            var (sl, hl) = Snapping.Snap(minStart + dt, _snapCandidates, threshold, _s.SnapTargets, _s.Fps);
            var (sr, hr) = Snapping.Snap(maxEnd + dt, _snapCandidates, threshold, _s.SnapTargets, _s.Fps);
            if (hl && (!hr || Math.Abs(sl - (minStart + dt)) <= Math.Abs(sr - (maxEnd + dt)))) { dt = sl - minStart; SnapLine = sl; }
            else if (hr) { dt = sr - maxEnd; SnapLine = sr; }
            else dt = FrameRates.SnapToFrame(minStart + dt, _s.Fps) - minStart;
        }
        if (minStart + dt < 0) dt = -minStart;

        // Vertical: move between tracks of the same kind as the grabbed clip.
        var downRow = RowAt(_downPos.Y);
        var nowRow = RowAt(p.Y);
        int dTrack = 0;
        if (downRow != null && nowRow != null && downRow.Value.Track.Kind == nowRow.Value.Track.Kind)
        {
            var kindList = seq.Tracks.Where(t => t.Kind == downRow.Value.Track.Kind).ToList();
            dTrack = kindList.IndexOf(nowRow.Value.Track) - kindList.IndexOf(downRow.Value.Track);
        }
        var kind = downRow?.Track.Kind;
        bool trackMoveValid = dTrack != 0 && _orig.All(kv =>
        {
            var orig = seq.FindTrack(kv.Value.TrackId)!;
            if (orig.Kind != kind) return true;
            var list = seq.Tracks.Where(t => t.Kind == orig.Kind).ToList();
            int ni = list.IndexOf(orig) + dTrack;
            return ni >= 0 && ni < list.Count && !list[ni].Locked;
        });

        foreach (var (id, o) in _orig)
        {
            var c = FindClip(id);
            if (c == null) continue;
            c.Start = o.Start + dt;
            var origTrack = seq.FindTrack(o.TrackId)!;
            var target = origTrack;
            if (trackMoveValid && origTrack.Kind == kind)
            {
                var list = seq.Tracks.Where(t => t.Kind == origTrack.Kind).ToList();
                target = list[list.IndexOf(origTrack) + dTrack];
            }
            var cur = seq.FindTrackOf(c)!;
            if (cur != target) { cur.Clips.Remove(c); target.Clips.Add(c); }
        }
        foreach (var t in seq.Tracks) t.SortClips();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag == DragMode.Marquee)
        {
            if (!_moved)
            {
                _s.Playhead = SnapTime(TimeAt(p.X), playhead: false);   // Vegas: click empty space = move cursor
            }
            else
            {
                var rect = new Rect(_downPos, p);
                var hits = new List<Clip>();
                foreach (var (track, top, height) in Rows())
                    foreach (var c in track.Clips)
                        if (ClipRect(c, top, height).IntersectsWith(rect)) hits.Add(c);
                _s.Select(hits, add: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            }
        }
        else if (_drag == DragMode.Move && !_moved && Keyboard.Modifiers == ModifierKeys.None)
        {
            // Plain click on a clip: select it alone and park the playhead there.
            if (FindClip(_dragClipId) is { } c) _s.Select([c]);
            _s.Playhead = SnapTime(TimeAt(p.X), playhead: false);
        }
        FinishDrag(commit: true);
    }

    private void FinishDrag(bool commit)
    {
        var mode = _drag;
        _drag = DragMode.None;
        SnapLine = -1;
        _snapCandidates = [];
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (_s.History.InTransaction)
        {
            if (commit) _s.History.Commit(); else _s.History.Cancel();
        }
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    /// <summary>Esc during a drag restores the state from before the drag.</summary>
    public bool CancelDrag()
    {
        if (_drag == DragMode.None) return false;
        FinishDrag(commit: false);
        return true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag == DragMode.Pan) _drag = DragMode.None;
        else if (_drag != DragMode.None) FinishDrag(commit: true);
        base.OnLostMouseCapture(e);
    }

    private void UpdateCursor(Point p)
    {
        Cursor c = Cursors.Arrow;
        if (p.Y < LoopBarHeight && p.X > HeaderWidth)
        {
            var sq = _s.Sequence;
            c = sq.LoopStart is long a && sq.LoopEnd is long b && b > a
                ? (Math.Abs(p.X - X(a)) <= 6 || Math.Abs(p.X - X(b)) <= 6 ? Cursors.SizeWE : p.X > X(a) && p.X < X(b) ? Cursors.SizeAll : Cursors.IBeam)
                : Cursors.IBeam;
        }
        else if (p.Y < RulerHeight && p.X > HeaderWidth) c = Cursors.IBeam;
        else if (p.X < HeaderWidth)
        {
            var row = RowAt(p.Y);
            if (row != null && p.Y > row.Value.Top + row.Value.Height - 5) c = Cursors.SizeNS;
        }
        else if (HitClip(p) is { } hit)
        {
            var (clip, track, r) = hit;
            if (p.Y < r.Top + 9) c = Cursors.Hand;
            else if (p.X < r.Left + EdgeGrab || p.X > r.Right - EdgeGrab) c = Cursors.SizeWE;
            else if (r.Height > 30 && Math.Abs(p.Y - LevelY(track, clip, r)) < 3 && !IsLevelAnimated(track, clip)) c = Cursors.SizeNS;
            else c = Cursors.SizeAll;
        }
        Cursor = c;
    }

    // ------------------------------------------------------------------ drag & drop from bins / Explorer
    protected override void OnDragOver(DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent("BadCut.Media") || e.Data.GetDataPresent(PresetGallery.DataFormat) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    protected override void OnDrop(DragEventArgs e)
    {
        var p = e.GetPosition(this);
        long t = Math.Max(0, SnapTime(TimeAt(Math.Max(p.X, HeaderWidth))));
        DropRequested?.Invoke(e.Data, t, RowAt(p.Y)?.Track);
        e.Handled = true;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        ViewChanged?.Invoke();
    }
}

/// <summary>Lightweight overlay so moving the playhead never re-renders the whole timeline.</summary>
public sealed class PlayheadLayer : FrameworkElement
{
    private readonly TimelineView _tl;
    private readonly EditorSession _s;
    private readonly Pen _pen = Palette.P(Palette.B("C.Accent"), 1.5);
    private readonly Pen _snap = Palette.P(Palette.B(Color.FromRgb(255, 214, 102)), 1);
    private readonly Brush _head = Palette.B("C.Accent");

    public PlayheadLayer(TimelineView tl, EditorSession s)
    {
        _tl = tl;
        _s = s;
        IsHitTestVisible = false;
        s.PlayheadChanged += InvalidateVisual;
        tl.ViewChanged += InvalidateVisual;
        s.ProjectChanged += InvalidateVisual;
    }

    private readonly Brush _bg = Palette.B("C.Bg1"), _text = Palette.B("C.Text");

    protected override void OnRender(DrawingContext dc)
    {
        // Timecode readout in the header corner lives here so it updates without redrawing the timeline.
        dc.DrawRectangle(_bg, null, new Rect(0, 0, TimelineView.HeaderWidth - 1, TimelineView.RulerHeight - 1));
        var tc = new FormattedText(Timecode.Format(_s.Playhead, _s.Fps), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Palette.Mono, 17, _text, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(tc, new Point(14, 9));
        dc.PushClip(new RectangleGeometry(new Rect(TimelineView.HeaderWidth, 0, Math.Max(0, ActualWidth - TimelineView.HeaderWidth), ActualHeight)));
        if (_tl.SnapLine >= 0)
        {
            double sx = _tl.X(_tl.SnapLine);
            dc.DrawLine(_snap, new Point(sx, TimelineView.RulerHeight), new Point(sx, ActualHeight));
        }
        double x = Math.Round(_tl.X(_s.Playhead)) + 0.5;
        dc.DrawLine(_pen, new Point(x, 10), new Point(x, ActualHeight));
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(new Point(x - 7, 14), true, true);
            ctx.PolyLineTo([new Point(x + 7, 14), new Point(x + 7, 22), new Point(x, 30), new Point(x - 7, 22)], true, false);
        }
        dc.DrawGeometry(_head, null, g);
        dc.Pop();
    }
}

/// <summary>
/// Thin level bars on the audio track headers while playing (the same levels as the mixer's meters), drawn on their
/// own layer so they can move every frame without redrawing the timeline.
/// </summary>
public sealed class TrackLevelsLayer : FrameworkElement
{
    private readonly TimelineView _tl;
    private readonly Dictionary<Guid, double> _shown = [];          // dB, with the meters' fall-back
    private DateTime _last = DateTime.UtcNow;
    private static readonly Brush Back = Palette.B(Color.FromArgb(90, 0, 0, 0));
    private static readonly Brush Green = Palette.B(Color.FromRgb(0x4C, 0xD9, 0x7B)), Yellow = Palette.B(Color.FromRgb(0xF2, 0xE0, 0x5A)), Red = Palette.B(Color.FromRgb(0xFF, 0x4A, 0x55));

    public TrackLevelsLayer(TimelineView tl)
    {
        _tl = tl;
        IsHitTestVisible = false;
        tl.TrackLevelsChanged += InvalidateVisual;
        tl.ViewChanged += InvalidateVisual;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var now = DateTime.UtcNow;
        double fall = 20 * Math.Clamp((now - _last).TotalSeconds, 0, 0.1);
        _last = now;
        var levels = _tl.TrackLevels;
        dc.PushClip(new RectangleGeometry(new Rect(0, TimelineView.RulerHeight, TimelineView.HeaderWidth, Math.Max(0, ActualHeight - TimelineView.RulerHeight))));
        foreach (var (track, top, height) in _tl.TrackRows)
        {
            if (track.Kind != TrackKind.Audio) continue;
            float lin = levels?.Invoke(track.Id) ?? 0;
            double db = lin <= 1e-6 ? -60 : Math.Max(-60, 20 * Math.Log10(lin));
            double shown = Math.Max(db, (_shown.TryGetValue(track.Id, out var s) ? s : -60) - fall);
            _shown[track.Id] = shown;
            if (shown <= -59.5 && levels == null) continue;
            // A thin bar along the bottom of the header, left to right (the colour stripe on the left is the track's own).
            var bar = new Rect(12, top + height - 6, TimelineView.HeaderWidth - 20, 3);
            dc.DrawRectangle(Back, null, bar);
            double f = (shown + 60) / 60;
            dc.DrawRectangle(shown > -1 ? Red : shown > -9 ? Yellow : Green, null, new Rect(bar.Left, bar.Top, bar.Width * f, bar.Height));
        }
        dc.Pop();
        // Keep falling back after playback stops, then rest.
        if (levels == null && _shown.Values.Any(v => v > -59.5)) Dispatcher.BeginInvoke(InvalidateVisual, System.Windows.Threading.DispatcherPriority.Render);
    }
}
