using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using BadCut.Core.Model;

namespace BadCut.App.Controls;

/// <summary>
/// One colour wheel (lift, gamma or gain): drag the puck towards a colour to push that range of the picture towards
/// it (further = stronger, Ctrl = fine), double-click the disc to centre it; the slider below is the range's
/// brightness (double-click: back to 0). Reports live changes while dragging, plus where a drag starts and ends, so the
/// Inspector can make one undo step of it.
/// </summary>
public sealed class ColorWheelControl : StackPanel
{
    private const double Size = 104;
    private readonly Canvas _disc = new() { Width = Size, Height = Size, Cursor = Cursors.Cross };
    private readonly Ellipse _puck = new() { Width = 12, Height = 12, Stroke = Brushes.White, StrokeThickness = 2, Fill = new SolidColorBrush(Color.FromArgb(90, 0, 0, 0)), IsHitTestVisible = false };
    private readonly Slider _master = new() { Minimum = -1, Maximum = 1, SmallChange = 0.01, LargeChange = 0.1, Margin = new Thickness(2, 6, 2, 0) };
    private readonly TextBlock _readout = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center };
    private double _x, _y, _m;
    private bool _updating;
    private Point? _dragFrom;
    private (double X, double Y) _dragStart;

    public event Action? EditStarted, EditEnded;
    /// <summary>Live: puck x, y (−1..1, y up) and master (−1..1).</summary>
    public event Action<double, double, double>? ValueChanged;

    public ColorWheelControl(string title)
    {
        Width = Size + 8;
        Margin = new Thickness(0, 0, 6, 0);
        var header = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
        Children.Add(header);

        _disc.Children.Add(new Image { Source = DiscImage, Width = Size, Height = Size });
        _disc.Children.Add(new Line { X1 = Size / 2 - 4, X2 = Size / 2 + 4, Y1 = Size / 2, Y2 = Size / 2, Stroke = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), IsHitTestVisible = false });
        _disc.Children.Add(new Line { Y1 = Size / 2 - 4, Y2 = Size / 2 + 4, X1 = Size / 2, X2 = Size / 2, Stroke = new SolidColorBrush(Color.FromArgb(120, 0, 0, 0)), IsHitTestVisible = false });
        _disc.Children.Add(_puck);
        _disc.Background = Brushes.Transparent;
        _disc.ToolTip = "Drag towards a colour to tint this range (Ctrl: fine). Double-click to centre.";
        _disc.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { EditStarted?.Invoke(); _x = _y = 0; Place(); ValueChanged?.Invoke(_x, _y, _m); EditEnded?.Invoke(); e.Handled = true; return; }
            _dragFrom = e.GetPosition(_disc);
            _dragStart = (_x, _y);
            _disc.CaptureMouse();
            EditStarted?.Invoke();
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) MoveTo(_dragFrom.Value);   // click puts the puck there
            e.Handled = true;
        };
        _disc.MouseMove += (_, e) =>
        {
            if (_dragFrom is not Point from || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(_disc);
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                // Fine: a tenth of the mouse movement, from where the drag started.
                double r = Size / 2;
                SetPuck(_dragStart.X + (p.X - from.X) / r * 0.1, _dragStart.Y - (p.Y - from.Y) / r * 0.1);
            }
            else MoveTo(p);
        };
        _disc.MouseLeftButtonUp += (_, _) => EndDrag();
        _disc.LostMouseCapture += (_, _) => EndDrag();
        Children.Add(new Border { Child = _disc, HorizontalAlignment = HorizontalAlignment.Center });

        _master.ToolTip = $"{title} brightness (double-click: 0)";
        _master.PreviewMouseLeftButtonDown += (_, e) => { if (e.ClickCount == 1) EditStarted?.Invoke(); };
        _master.PreviewMouseLeftButtonUp += (_, _) => EditEnded?.Invoke();
        _master.MouseDoubleClick += (_, _) => { EditStarted?.Invoke(); _master.Value = 0; EditEnded?.Invoke(); };
        _master.ValueChanged += (_, e) =>
        {
            if (_updating) return;
            _m = Math.Round(e.NewValue, 2);
            UpdateReadout();
            ValueChanged?.Invoke(_x, _y, _m);
        };
        Children.Add(_master);
        _readout.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        Children.Add(_readout);
        Place();
    }

    private void EndDrag()
    {
        if (_dragFrom == null) return;
        _dragFrom = null;
        if (_disc.IsMouseCaptured) _disc.ReleaseMouseCapture();
        EditEnded?.Invoke();
    }

    private void MoveTo(Point p)
    {
        double r = Size / 2;
        SetPuck((p.X - r) / r, -(p.Y - r) / r);
    }

    private void SetPuck(double x, double y)
    {
        double len = Math.Sqrt(x * x + y * y);
        if (len > 1) { x /= len; y /= len; }
        if (len < 0.04) { x = 0; y = 0; }                       // a little dead zone: easy to get back to neutral
        _x = Math.Round(x, 3); _y = Math.Round(y, 3);
        Place();
        ValueChanged?.Invoke(_x, _y, _m);
    }

    /// <summary>Shows the model's values (after undo, another clip…) without reporting a change.</summary>
    public void Show(double x, double y, double master)
    {
        if (_dragFrom != null) return;
        _x = x; _y = y; _m = master;
        _updating = true;
        _master.Value = master;
        _updating = false;
        Place();
    }

    private void Place()
    {
        double r = Size / 2;
        Canvas.SetLeft(_puck, r + _x * r - _puck.Width / 2);
        Canvas.SetTop(_puck, r - _y * r - _puck.Height / 2);
        UpdateReadout();
    }

    private void UpdateReadout()
    {
        double amount = Math.Sqrt(_x * _x + _y * _y);
        string colour = amount < 1e-3 ? "neutral" : $"{HueName(Math.Atan2(_y, _x) * 180 / Math.PI)} {amount * 100:0}%";
        _readout.Text = $"{colour} · {(_m >= 0 ? "+" : "")}{_m:0.00}";
    }

    private static string HueName(double deg)
    {
        deg = (deg % 360 + 360) % 360;
        string[] names = ["red", "orange", "yellow", "lime", "green", "teal", "cyan", "azure", "blue", "violet", "magenta", "pink"];
        return names[(int)Math.Round(deg / 30) % 12];
    }

    // ------------------------------------------------------------------ the disc picture (drawn once)

    private static readonly ImageSource DiscImage = MakeDisc();

    private static ImageSource MakeDisc()
    {
        const int n = 208;                                         // 2× for sharp edges on high-DPI screens
        var px = new byte[n * n * 4];
        double r = n / 2.0;
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
            {
                double dx = (i + 0.5 - r) / r, dy = -(j + 0.5 - r) / r, d = Math.Sqrt(dx * dx + dy * dy);
                if (d > 1) continue;
                var (cr, cg, cb) = ColorWheels.HueToRgb(Math.Atan2(dy, dx) * 180 / Math.PI);
                double s = Math.Pow(d, 0.8) * 0.85, grey = 0.32;               // grey centre, colour towards the rim
                double edge = Math.Clamp((1 - d) * r, 0, 1);                    // antialiased rim
                int o = (j * n + i) * 4;
                px[o + 2] = (byte)(255 * edge * (grey + (cr * 0.9 - grey) * s));
                px[o + 1] = (byte)(255 * edge * (grey + (cg * 0.9 - grey) * s));
                px[o] = (byte)(255 * edge * (grey + (cb * 0.9 - grey) * s));
                px[o + 3] = (byte)(255 * edge);
            }
        var bmp = BitmapSource.Create(n, n, 96, 96, PixelFormats.Pbgra32, null, px, n * 4);
        bmp.Freeze();
        return bmp;
    }
}
