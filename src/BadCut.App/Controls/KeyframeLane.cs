using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.App.Controls;

/// <summary>One row of the lane: a label and the parameters that are keyframed together.</summary>
public sealed record KeyframeRow(string Label, IReadOnlyList<string> ParamIds);

/// <summary>
/// The keyframe lane (Vegas's strip under an effect): a ruler for one clip, a diamond per keyframe of each row,
/// and the cursor (the timeline playhead). Click a row to pick it and move the cursor, drag a diamond to move it (one
/// undo step), right-click a diamond to delete it or change how it moves. The buttons above work on the picked row
/// (+ / delete / clear) or on all rows (jump). Generic: any group of clip parameters can be a row.
/// </summary>
public sealed class KeyframeLane : DockPanel
{
    private readonly LaneView _view;

    private readonly TextBlock _rowLabel = new() { VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new Thickness(6, 0, 0, 0) };

    public KeyframeLane(EditorSession s, Guid clipId, IReadOnlyList<KeyframeRow> rows)
    {
        _view = new LaneView(s, clipId, rows);
        _view.SelectedRowChanged += () => _rowLabel.Text = rows.Count > 1 ? "Row: " + rows[_view.SelectedRow].Label : "";
        _view.ToolTip = "Click: pick a row and move the cursor · drag ◆: move it · right-click ◆: delete / how it moves";
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        Button B(string glyph, string tip, Action a)
        {
            var b = new Button { Content = new TextBlock { Text = glyph, Style = (Style)Application.Current.Resources["Icon"], FontSize = 12 }, ToolTip = tip, Width = 30, Height = 26, Padding = new Thickness(0), Margin = new Thickness(0, 0, 4, 0) };
            b.Click += (_, _) => a();
            bar.Children.Add(b);
            return b;
        }
        B("\uE892", "Previous keyframe", () => _view.Jump(-1));
        B("\uE710", "Add a keyframe at the cursor (picked row)", () => _view.AddAtCursor());
        B("\uE738", "Delete the picked row's keyframe at the cursor", () => _view.DeleteAtCursor());
        B("\uE893", "Next keyframe", () => _view.Jump(1));
        B("\uE74D", "Remove all of the picked row's keyframes (keep its values at the cursor)", () => _view.ClearAll());
        _rowLabel.SetResourceReference(TextBlock.ForegroundProperty, "TextFaint");
        bar.Children.Add(_rowLabel);
        SetDock(bar, Dock.Top);
        Children.Add(bar);
        Children.Add(_view);
    }

    public void Refresh() => _view.InvalidateVisual();

    private sealed class LaneView : FrameworkElement
    {
        private const double LabelWidth = 96, RulerHeight = 20, RowHeight = 26;
        private readonly EditorSession _s;
        private readonly Guid _clipId;
        private readonly IReadOnlyList<KeyframeRow> _rows;
        private (int Row, long Time)? _drag;
        private bool _scrubbing;
        private int _selected = -1;

        /// <summary>The row the +, delete and clear buttons act on.</summary>
        public int SelectedRow
        {
            get
            {
                if (_selected < 0 && Clip is { } c)                          // default: the first animated row, else the first
                    _selected = Math.Max(0, Enumerable.Range(0, _rows.Count).FirstOrDefault(r => KeyframeOps.IsAnimated(c, _rows[r].ParamIds), 0));
                return Math.Clamp(_selected, 0, _rows.Count - 1);
            }
            set { _selected = Math.Clamp(value, 0, _rows.Count - 1); SelectedRowChanged?.Invoke(); InvalidateVisual(); }
        }

        public event Action? SelectedRowChanged;

        private readonly Brush _bg = Palette.B("C.Bg0"), _rowBg = Palette.B("C.Bg2"), _text = Palette.B("C.TextDim"), _faint = Palette.B("C.TextFaint");
        private readonly Brush _key = Palette.B("C.Accent"), _keyAtCursor = Brushes.White, _picked = Palette.B(Palette.C("C.Accent"), 0.18);
        private readonly Pen _cursor = Palette.P(Brushes.White, 1.5), _tick = Palette.P(Palette.B("C.Bg4"), 1), _segment = Palette.P(Palette.B(Palette.C("C.Accent"), 0.5), 2);

        public LaneView(EditorSession s, Guid clipId, IReadOnlyList<KeyframeRow> rows)
        {
            _s = s; _clipId = clipId; _rows = rows;
            Height = RulerHeight + rows.Count * RowHeight + 4;
            Focusable = true;
            Loaded += (_, _) => SelectedRowChanged?.Invoke();
        }

        private Clip? Clip => _s.Sequence.AllClips.FirstOrDefault(c => c.Id == _clipId);
        private long Cursor(Clip c) => Math.Clamp(FrameRates.SnapToFrame(_s.Playhead, _s.Fps) - c.Start, 0, c.Duration);
        private double X(Clip c, long local) => LabelWidth + (c.Duration <= 0 ? 0 : local / (double)c.Duration * (ActualWidth - LabelWidth - 8));
        private long T(Clip c, double x) => (long)(Math.Clamp((x - LabelWidth) / Math.Max(1, ActualWidth - LabelWidth - 8), 0, 1) * c.Duration);
        private static double RowY(int r) => RulerHeight + r * RowHeight;

        protected override void OnRender(DrawingContext dc)
        {
            dc.DrawRectangle(_bg, null, new Rect(RenderSize));
            if (Clip is not { } c) return;
            // Ruler: as many labelled ticks as fit (a timecode needs ~80 px), at most 6.
            int ticks = Math.Clamp((int)((ActualWidth - LabelWidth) / 80), 1, 6);
            double lastLabelEnd = double.MinValue;
            for (int i = 0; i <= ticks; i++)
            {
                long t = c.Duration * i / ticks;
                double x = X(c, t);
                dc.DrawLine(_tick, new Point(x, RulerHeight - 6), new Point(x, ActualHeight));
                var ft = new FormattedText(Timecode.Format(t, _s.Fps), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Palette.Mono, 9.5, _faint, 1.0);
                double lx = Math.Min(x + 2, ActualWidth - ft.Width - 2);
                if (lx < lastLabelEnd + 6) continue;                       // squeezed against the edge: the tick, no label
                dc.DrawText(ft, new Point(lx, 2));
                lastLabelEnd = lx + ft.Width;
            }
            long cursor = Cursor(c);
            for (int r = 0; r < _rows.Count; r++)
            {
                double y = RowY(r);
                if (_rows.Count > 1 && r == SelectedRow) dc.DrawRectangle(_picked, null, new Rect(0, y + 1, ActualWidth, RowHeight - 2));
                dc.DrawRectangle(_rowBg, null, new Rect(LabelWidth, y + 2, Math.Max(0, ActualWidth - LabelWidth - 4), RowHeight - 4));
                dc.DrawText(new FormattedText(_rows[r].Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Palette.Ui, 11.5, _text, 1.0), new Point(6, y + 6));
                var times = KeyframeOps.Times(c, _rows[r].ParamIds);
                for (int i = 0; i + 1 < times.Count; i++)                    // segments between keyframes
                    dc.DrawLine(_segment, new Point(X(c, times[i]), y + RowHeight / 2), new Point(X(c, times[i + 1]), y + RowHeight / 2));
                foreach (var t in times) Diamond(dc, X(c, t), y + RowHeight / 2, t == cursor ? _keyAtCursor : _key);
            }
            double cx = X(c, cursor);
            dc.DrawLine(_cursor, new Point(cx, 0), new Point(cx, ActualHeight));
        }

        private static void Diamond(DrawingContext dc, double x, double y, Brush b)
        {
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(new Point(x, y - 6), true, true);
                ctx.PolyLineTo([new Point(x + 6, y), new Point(x, y + 6), new Point(x - 6, y)], true, false);
            }
            g.Freeze();
            dc.DrawGeometry(b, Palette.P(Brushes.Black, 1), g);
        }

        private (int Row, long Time)? HitKey(Clip c, Point p)
        {
            for (int r = 0; r < _rows.Count; r++)
            {
                if (p.Y < RowY(r) || p.Y > RowY(r) + RowHeight) continue;
                foreach (var t in KeyframeOps.Times(c, _rows[r].ParamIds))
                    if (Math.Abs(X(c, t) - p.X) <= 7) return (r, t);
            }
            return null;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            Focus();
            if (Clip is not { } c) return;
            var p = e.GetPosition(this);
            int row = (int)Math.Floor((p.Y - RulerHeight) / RowHeight);
            if (row >= 0 && row < _rows.Count && row != SelectedRow) SelectedRow = row;
            if (p.X < LabelWidth) { e.Handled = true; return; }              // the label just picks the row
            if (HitKey(c, p) is { } hit)
            {
                _drag = hit;
                _s.History.Begin("Move keyframe");
                _s.Playhead = c.Start + hit.Time;
            }
            else
            {
                _scrubbing = true;
                _s.Playhead = c.Start + T(c, p.X);
            }
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!IsMouseCaptured || Clip is not { } c) return;
            var p = e.GetPosition(this);
            long t = FrameRates.SnapToFrame(c.Start + T(c, p.X), _s.Fps) - c.Start;
            if (_drag is { } d)
            {
                long landed = KeyframeOps.MoveKeyframe(c, _rows[d.Row].ParamIds, d.Time, t);
                _drag = (d.Row, landed);
                _s.Playhead = c.Start + landed;
                _s.History.NotifyLiveChange();
            }
            else if (_scrubbing) _s.Playhead = c.Start + t;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_drag != null) { _s.History.Commit(); _drag = null; }
            _scrubbing = false;
            ReleaseMouseCapture();
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            if (Clip is not { } c || HitKey(c, e.GetPosition(this)) is not { } hit) return;
            var ids = _rows[hit.Row].ParamIds;
            var menu = new ContextMenu();
            void Add(string header, Action a, bool check = false) { var mi = new MenuItem { Header = header, IsChecked = check }; mi.Click += (_, _) => a(); menu.Items.Add(mi); }
            Add("Delete keyframe", () => Edit("Delete keyframe", cl => KeyframeOps.DeleteKeyframe(cl, ids, hit.Time)));
            menu.Items.Add(new Separator());
            var current = ids.Select(id => c.Params.TryGetValue(id, out var v) ? v.Keyframes.FirstOrDefault(k => k.Time == hit.Time)?.Interp : null).FirstOrDefault(x => x != null);
            foreach (var (interp, label) in new[] { (Interpolation.Linear, "Linear (steady)"), (Interpolation.Smooth, "Smooth (ease in and out)"), (Interpolation.Hold, "Hold (jump at the next keyframe)") })
                Add(label, () => Edit("Keyframe: " + interp, cl => KeyframeOps.SetInterpolation(cl, ids, hit.Time, interp)), current == interp);
            menu.PlacementTarget = this;
            menu.IsOpen = true;
            e.Handled = true;
        }

        private void Edit(string label, Action<Clip> a) =>
            _s.Execute(label, p => { if (p.ActiveSequence.AllClips.FirstOrDefault(x => x.Id == _clipId) is { } cl) a(cl); });

        private IReadOnlyList<string> AllIds => _rows.SelectMany(r => r.ParamIds).Distinct().ToList();

        private IReadOnlyList<string> PickedIds => _rows[SelectedRow].ParamIds;

        public void AddAtCursor()
        {
            if (Clip is not { } c) return;
            long t = Cursor(c);
            var ids = PickedIds.ToList();
            Edit($"Add keyframe ({_rows[SelectedRow].Label})", cl => KeyframeOps.AddKeyframe(cl, ids, t));
        }

        public void DeleteAtCursor()
        {
            if (Clip is not { } c) return;
            long t = Cursor(c);
            var ids = PickedIds;
            Edit($"Delete keyframe ({_rows[SelectedRow].Label})", cl => KeyframeOps.DeleteKeyframe(cl, ids, t));
        }

        public void ClearAll()
        {
            if (Clip is not { } c) return;
            long t = Cursor(c);
            var ids = PickedIds;
            Edit($"Remove keyframes ({_rows[SelectedRow].Label})", cl => KeyframeOps.ClearKeyframes(cl, ids, t));
        }

        public void Jump(int dir)
        {
            if (Clip is not { } c) return;
            long t = Cursor(c);
            long? to = dir < 0 ? KeyframeOps.Previous(c, AllIds, t) : KeyframeOps.Next(c, AllIds, t);
            if (to is long x) _s.Playhead = c.Start + x;
        }
    }
}
