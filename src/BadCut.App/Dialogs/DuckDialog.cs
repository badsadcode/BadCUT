using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using BadCut.Core.Model;
using BadCut.Playback;

namespace BadCut.App.Dialogs;

/// <summary>Auto-duck: which tracks get quieter, which ones are the voice, and how deep / fast.</summary>
public sealed class DuckDialog : DialogBase
{
    private readonly List<(Track Track, CheckBox Music, CheckBox Voice)> _rows = [];
    private readonly Slider _amount = new() { Minimum = -30, Maximum = -3, Value = -12, SmallChange = 1, LargeChange = 3, IsSnapToTickEnabled = true, TickFrequency = 1 };
    private readonly Slider _sensitivity = new() { Minimum = -60, Maximum = -20, Value = -40, SmallChange = 1, LargeChange = 5, IsSnapToTickEnabled = true, TickFrequency = 1 };
    private readonly TextBox _down = new() { Width = 60 }, _up = new() { Width = 60 }, _hold = new() { Width = 60 };

    public IReadOnlyList<Guid> MusicTracks => _rows.Where(r => r.Music.IsChecked == true).Select(r => r.Track.Id).ToList();
    public IReadOnlyList<Guid> VoiceTracks => _rows.Where(r => r.Voice.IsChecked == true).Select(r => r.Track.Id).ToList();
    public DuckSettings Settings { get; private set; } = new();

    private DuckDialog(Window owner, Sequence seq, ICollection<Guid> preferredMusic, DuckSettings last) : base(owner, "Auto-duck music under voice", 460)
    {
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Text = "BadCUT listens to the voice tracks and turns the music down wherever someone talks. It writes volume " +
                   "keyframes on the music clips: you'll see the dips on the clips and can drag them. Ctrl+Z undoes it; " +
                   "running it again replaces the earlier dips.",
        });

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        void Cell(UIElement e, int row, int col) { Grid.SetRow(e, row); Grid.SetColumn(e, col); grid.Children.Add(e); }
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Cell(new TextBlock { Text = "Audio track", Style = Dim }, 0, 0);
        Cell(new TextBlock { Text = "Music (dips)", Style = Dim }, 0, 1);
        Cell(new TextBlock { Text = "Voice (listen)", Style = Dim }, 0, 2);

        var audio = seq.AudioTracks.ToList();
        bool anyPreferred = audio.Any(t => preferredMusic.Contains(t.Id));
        foreach (var t in audio)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            bool music = anyPreferred ? preferredMusic.Contains(t.Id) : t.Name.Contains("music", StringComparison.OrdinalIgnoreCase);
            bool voice = !music && t.Clips.Count > 0;
            var m = new CheckBox { IsChecked = music, Margin = new Thickness(0, 4, 0, 0) };
            var v = new CheckBox { IsChecked = voice, Margin = new Thickness(0, 4, 0, 0) };
            m.Checked += (_, _) => v.IsChecked = false;                    // a track can't duck under itself
            v.Checked += (_, _) => m.IsChecked = false;
            Cell(new TextBlock { Text = t.Name + (t.Clips.Count == 0 ? "  (empty)" : ""), Margin = new Thickness(0, 4, 0, 0) }, row, 0);
            Cell(m, row, 1);
            Cell(v, row, 2);
            _rows.Add((t, m, v));
        }
        root.Children.Add(grid);

        _amount.Value = last.DuckDb;
        _sensitivity.Value = last.ThresholdDb;
        _down.Text = Num(last.FadeDownSeconds); _up.Text = Num(last.FadeUpSeconds); _hold.Text = Num(last.HoldSeconds);
        root.Children.Add(SliderRow("Turn music down by", _amount, v => $"{v:0} dB"));
        root.Children.Add(SliderRow("Voice sensitivity", _sensitivity, v => $"{v:0} dB"));
        root.Children.Add(new TextBlock { Style = Dim, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, Text = "Sensitivity: sounds louder than this count as talking. Background noise ducks the music too? Move it right. Quiet words missed? Move it left." });

        var timing = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        void Box(string label, TextBox box, string tip)
        {
            timing.Children.Add(new TextBlock { Text = label, ToolTip = tip, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
            box.Margin = new Thickness(0, 0, 14, 0); box.ToolTip = tip; timing.Children.Add(box);
        }
        Box("Down (s)", _down, "The music starts going down this long before the voice, so the first word is clear");
        Box("Up (s)", _up, "How long the music takes to come back after the voice stops");
        Box("Hold (s)", _hold, "Pauses shorter than this stay ducked, so the music doesn't pump between sentences");
        root.Children.Add(timing);

        var ok = Primary("Duck");
        ok.Click += (_, _) =>
        {
            if (MusicTracks.Count == 0 || VoiceTracks.Count == 0) { MessageBox.Show(this, "Tick at least one music track and one voice track.", Title); return; }
            if (!TryNum(_down, out double d) || !TryNum(_up, out double u) || !TryNum(_hold, out double h)) { MessageBox.Show(this, "Times must be numbers of seconds (0–10).", Title); return; }
            Settings = last with { DuckDb = _amount.Value, ThresholdDb = _sensitivity.Value, FadeDownSeconds = d, FadeUpSeconds = u, HoldSeconds = h };
            DialogResult = true;
        };
        root.Children.Add(Buttons(Secondary("Cancel"), ok));
        Content = root;
    }

    private static Style Dim => (Style)Application.Current.Resources["Dim"];
    private static string Num(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static bool TryNum(TextBox b, out double v) =>
        double.TryParse(b.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v is >= 0 and <= 10;

    private static FrameworkElement SliderRow(string label, Slider s, Func<double, string> fmt)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        var val = new TextBlock { Text = fmt(s.Value), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        s.ValueChanged += (_, _) => val.Text = fmt(s.Value);
        s.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(s, 1); Grid.SetColumn(val, 2);
        g.Children.Add(l); g.Children.Add(s); g.Children.Add(val);
        return g;
    }

    /// <summary>Asks; null when cancelled.</summary>
    public static DuckDialog? Ask(Window owner, Sequence seq, ICollection<Guid> preferredMusic, DuckSettings last)
    {
        var d = new DuckDialog(owner, seq, preferredMusic, last);
        return d.ShowDialog() == true ? d : null;
    }
}
