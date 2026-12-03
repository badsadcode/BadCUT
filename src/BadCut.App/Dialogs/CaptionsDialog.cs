using System.Windows;
using System.Windows.Controls;
using BadCut.Core.Model;
using BadCut.Playback;
using BadCut.Timeline;

namespace BadCut.App.Dialogs;

/// <summary>Auto-captions: which tracks are speech, the language, caption length, range and words to spell right.</summary>
public sealed class CaptionsDialog : DialogBase
{
    public static readonly (string Code, string Name)[] Languages =
    [
        ("auto", "Detect automatically"), ("en", "English"), ("pl", "Polski (Polish)"), ("de", "Deutsch"), ("es", "Español"), ("fr", "Français"),
        ("it", "Italiano"), ("pt", "Português"), ("nl", "Nederlands"), ("sv", "Svenska"), ("cs", "Čeština"), ("uk", "Українська"),
        ("ru", "Русский"), ("ja", "日本語"), ("zh", "中文"), ("ko", "한국어"),
    ];

    private readonly List<(Track Track, CheckBox Box)> _tracks = [];
    private readonly ComboBox _language = new() { ItemsSource = Languages.Select(l => l.Name).ToList(), SelectedIndex = 0 };
    private readonly ComboBox _length = new() { ItemsSource = new[] { "Short: a few words at a time (vertical videos, Shorts)", "Normal: one line (16:9 videos)" } };
    private readonly ComboBox _range = new();
    private readonly TextBox _prompt = new() { ToolTip = "Names, brands and unusual words, separated by commas: the recogniser spells them like this." };

    public IReadOnlyList<Guid> VoiceTracks => _tracks.Where(t => t.Box.IsChecked == true).Select(t => t.Track.Id).ToList();
    public string Language => Languages[Math.Max(0, _language.SelectedIndex)].Code;
    public CaptionLayout Layout => _length.SelectedIndex == 0 ? new CaptionLayout { MaxChars = 26, MaxSeconds = 3 } : new CaptionLayout();
    public bool SelectionOnly => _range.SelectedIndex == 1;
    public string Prompt => _prompt.Text;

    private CaptionsDialog(Window owner, Project p, Sequence seq, WhisperEngine engine, string lastLanguage, string lastPrompt) : base(owner, "Auto-captions", 500)
    {
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
            Text = "BadCUT listens to the speech and writes captions onto a \"Captions\" track, as title clips you can edit, " +
                   "move and restyle. It all happens on this PC: nothing is uploaded.",
        });
        root.Children.Add(new TextBlock { Text = "Speech is on", Style = (Style)Application.Current.Resources["Dim"], Margin = new Thickness(0, 0, 0, 2) });
        foreach (var t in seq.AudioTracks)
        {
            bool likely = t.Clips.Count > 0 && !t.Name.Contains("music", StringComparison.OrdinalIgnoreCase) && !t.Name.Contains("sfx", StringComparison.OrdinalIgnoreCase);
            var cb = new CheckBox { Content = t.Name + (t.Clips.Count == 0 ? "  (empty)" : ""), IsChecked = likely, IsEnabled = t.Clips.Count > 0, Margin = new Thickness(0, 2, 0, 2) };
            root.Children.Add(cb);
            _tracks.Add((t, cb));
        }

        var g = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        void Row(string label, FrameworkElement e)
        {
            int r = g.RowDefinitions.Count;
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 8, 4) };
            e.Margin = new Thickness(0, 3, 0, 3);
            Grid.SetRow(l, r); Grid.SetRow(e, r); Grid.SetColumn(e, 1);
            g.Children.Add(l); g.Children.Add(e);
        }
        _language.SelectedIndex = Math.Max(0, Array.FindIndex(Languages, l => l.Code == lastLanguage));
        Row("Language", _language);
        _length.SelectedIndex = p.Settings.Height > p.Settings.Width ? 0 : 1;
        Row("Captions", _length);
        bool hasSel = seq.LoopEnd > seq.LoopStart;
        _range.ItemsSource = hasSel ? new[] { "Entire timeline", "Time selection only" } : new[] { "Entire timeline" };
        _range.SelectedIndex = hasSel ? 1 : 0;
        Row("Range", _range);
        _prompt.Text = lastPrompt;
        Row("Spell these right", _prompt);
        root.Children.Add(g);
        root.Children.Add(new TextBlock
        {
            Style = (Style)Application.Current.Resources["Dim"], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0),
            Text = $"Engine: whisper.cpp, model {engine.ModelName}, on the CPU. Roughly real time or faster; existing captions in the range are replaced.",
        });

        var ok = Primary("Make captions");
        ok.Click += (_, _) =>
        {
            if (VoiceTracks.Count == 0) { MessageBox.Show(this, "Tick at least one track with speech.", Title); return; }
            DialogResult = true;
        };
        root.Children.Add(Buttons(Secondary("Cancel"), ok));
        Content = root;
    }

    public static CaptionsDialog? Ask(Window owner, Project p, Sequence seq, WhisperEngine engine, string lastLanguage, string lastPrompt)
    {
        var d = new CaptionsDialog(owner, p, seq, engine, lastLanguage, lastPrompt);
        return d.ShowDialog() == true ? d : null;
    }
}
