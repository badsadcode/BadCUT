using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using BadCut.Core.Model;
using BadCut.Export;

namespace BadCut.App.Dialogs;

/// <summary>Extract audio: which streams of a file, in which format, to which folder.</summary>
public sealed class ExtractAudioDialog : DialogBase
{
    private readonly ComboBox _format = new()
    {
        ItemsSource = new[] { "Original (no re-encode, lossless, instant)", "WAV (24-bit)", "FLAC (lossless, smaller)", "MP3 (320 kbps)" },
        SelectedIndex = 0,
    };
    private readonly TextBox _folder = new();
    private readonly CheckBox _overwrite = new() { Content = "Overwrite files that already exist", Margin = new Thickness(0, 8, 0, 0) };
    private readonly List<CheckBox> _streams = [];
    private readonly TextBlock _preview = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 8, 0, 0) };
    private readonly MediaAsset _m;

    public ExtractFormat Format => (ExtractFormat)_format.SelectedIndex;
    public string Folder => _folder.Text.Trim();
    public bool Overwrite => _overwrite.IsChecked == true;
    public IReadOnlyList<int> Streams => _streams.Select((c, i) => (c, i)).Where(x => x.c.IsChecked == true).Select(x => x.i).ToList();

    private ExtractAudioDialog(Window owner, MediaAsset m, string folder) : base(owner, "Extract audio", 480)
    {
        _m = m;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = m.Name, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
        root.Children.Add(new TextBlock
        {
            Text = m.AudioStreamCount > 1 ? $"{m.AudioStreamCount} audio tracks: each becomes its own file." : "Its audio becomes a file of its own.",
            Style = (Style)Application.Current.Resources["Dim"], Margin = new Thickness(0, 2, 0, 10),
        });
        for (int i = 0; i < m.AudioStreamCount; i++)
        {
            var info = i < m.AudioStreams.Count ? m.AudioStreams[i] : null;
            var cb = new CheckBox { IsChecked = true, Margin = new Thickness(0, 2, 0, 2), Content = $"{i + 1}. {m.AudioStreamLabel(i)}" + (info != null ? $"   ({info.Codec}, {info.Channels} ch, {info.SampleRate / 1000.0:0.#} kHz)" : "") };
            cb.Click += (_, _) => UpdatePreview();
            if (m.AudioStreamCount > 1) root.Children.Add(cb);
            _streams.Add(cb);
        }

        root.Children.Add(new TextBlock { Text = "Format", Margin = new Thickness(0, 10, 0, 4) });
        _format.SelectionChanged += (_, _) => UpdatePreview();
        root.Children.Add(_format);
        root.Children.Add(new TextBlock { Text = "Folder", Margin = new Thickness(0, 10, 0, 4) });
        var row = new DockPanel();
        var browse = new Button { Content = "Browse…", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0) };
        browse.Click += (_, _) =>
        {
            var d = new OpenFolderDialog { Title = "Extract audio to…", InitialDirectory = Directory.Exists(Folder) ? Folder : null };
            if (d.ShowDialog(this) == true) { _folder.Text = d.FolderName; UpdatePreview(); }
        };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        _folder.Text = folder;
        _folder.TextChanged += (_, _) => UpdatePreview();
        row.Children.Add(_folder);
        root.Children.Add(row);
        root.Children.Add(_overwrite);
        _preview.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        root.Children.Add(_preview);

        var ok = Primary("Extract");
        ok.Click += (_, _) =>
        {
            if (Streams.Count == 0) { MessageBox.Show(this, "Tick at least one audio track.", Title); return; }
            if (Folder.Length == 0) { MessageBox.Show(this, "Choose a folder.", Title); return; }
            DialogResult = true;
        };
        root.Children.Add(Buttons(Secondary("Cancel"), ok));
        Content = root;
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        var names = Streams.Select(i => Path.GetFileName(AudioExtractor.OutputPath(_m, i, Format, Folder.Length > 0 ? Folder : "."))).ToList();
        _preview.Text = names.Count == 0 ? "" : "Files: " + string.Join(", ", names.Take(4)) + (names.Count > 4 ? $" and {names.Count - 4} more" : "");
    }

    public static ExtractAudioDialog? Ask(Window owner, MediaAsset m, string folder)
    {
        var d = new ExtractAudioDialog(owner, m, folder);
        return d.ShowDialog() == true ? d : null;
    }
}
