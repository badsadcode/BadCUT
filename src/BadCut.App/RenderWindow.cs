using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using BadCut.Export;

namespace BadCut.App;

/// <summary>
/// The render window: progress plus the nerd numbers (time left, finish time, fps, speed, size, bitrate…) and,
/// optionally, a live picture of the part being rendered. Closing it doesn't stop the render (the status bar keeps
/// going; click it to bring this back). Built in code like the other small windows.
/// </summary>
public sealed class RenderWindow : Window
{
    private readonly TextBlock _file = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _sub = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 10) };
    private readonly ProgressBar _bar = new() { Height = 6, Maximum = 1, BorderThickness = new Thickness(0) };
    private readonly TextBlock _percent = new() { FontSize = 26, FontWeight = FontWeights.SemiBold };
    private readonly TextBlock _stage = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(10, 0, 0, 5) };
    private readonly Dictionary<string, TextBlock> _values = [];
    private readonly Image _picture = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _pictureNote = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(20), FontSize = 11.5 };
    private readonly Border _pictureHost;
    private readonly CheckBox _showPicture = new() { Content = "Show the frame being rendered", Margin = new Thickness(0, 8, 0, 0) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
    private readonly Action _cancel;
    private string? _output;

    /// <summary>Whether to draw the live picture (persisted by the owner).</summary>
    public bool ShowPicture => _showPicture.IsChecked == true;
    public event Action<bool>? ShowPictureChanged;

    public RenderWindow(Window owner, bool showPicture, Action cancel)
    {
        Owner = owner;
        _cancel = cancel;
        Title = "Rendering — BadCUT";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.CanMinimize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = true;                      // a long render is something you alt-tab back to
        Background = Res("Bg1");
        Foreground = Res("Text");
        FontFamily = (FontFamily)Application.Current.Resources["UiFont"];
        FontSize = 12.5;
        UseLayoutRounding = true;
        Icon = owner.Icon;

        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        root.Children.Add(_file);
        _sub.Foreground = Res("TextDim");
        root.Children.Add(_sub);

        var pct = new StackPanel { Orientation = Orientation.Horizontal };
        pct.Children.Add(_percent);
        _stage.Foreground = Res("TextDim");
        pct.Children.Add(_stage);
        root.Children.Add(pct);
        _bar.Foreground = Res("Accent");
        _bar.Background = Res("Bg3");
        root.Children.Add(_bar);

        var grid = new Grid { Margin = new Thickness(0, 14, 0, 0) };
        for (int c = 0; c < 4; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = c % 2 == 0 ? new GridLength(108) : new GridLength(1, GridUnitType.Star) });
        string[,] layout =
        {
            { "Elapsed", "Time left" },
            { "Finishes at", "Speed" },
            { "Frame", "Average fps" },
            { "Rendered", "fps right now" },
            { "File size", "Bitrate" },
            { "Final size ≈", "Dup / dropped" },
        };
        for (int r = 0; r < layout.GetLength(0); r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int k = 0; k < 2; k++)
            {
                var label = new TextBlock { Text = layout[r, k], Foreground = Res("TextDim"), Margin = new Thickness(0, 3, 8, 3) };
                var value = new TextBlock { Text = "—", FontFamily = (FontFamily)Application.Current.Resources["MonoFont"], Margin = new Thickness(0, 3, 12, 3) };
                Grid.SetRow(label, r); Grid.SetColumn(label, k * 2);
                Grid.SetRow(value, r); Grid.SetColumn(value, k * 2 + 1);
                grid.Children.Add(label);
                grid.Children.Add(value);
                _values[layout[r, k]] = value;
            }
        }
        root.Children.Add(grid);

        _showPicture.IsChecked = showPicture;
        _showPicture.Checked += (_, _) => { UpdatePictureVisibility(); ShowPictureChanged?.Invoke(true); };
        _showPicture.Unchecked += (_, _) => { UpdatePictureVisibility(); ShowPictureChanged?.Invoke(false); };
        root.Children.Add(_showPicture);
        var pictureGrid = new Grid { Height = 270 };
        pictureGrid.Children.Add(_picture);
        _pictureNote.Foreground = Res("TextDim");
        pictureGrid.Children.Add(_pictureNote);
        _pictureHost = new Border { Background = Brushes.Black, Margin = new Thickness(0, 8, 0, 0), Child = pictureGrid };
        root.Children.Add(_pictureHost);
        UpdatePictureVisibility();

        root.Children.Add(_buttons);
        Content = root;
        ShowCancel();
    }

    private static Brush Res(string key) => (Brush)Application.Current.Resources[key];

    private bool _audioOnly;

    private void UpdatePictureVisibility()
    {
        _showPicture.Visibility = _audioOnly ? Visibility.Collapsed : Visibility.Visible;          // nothing to show for audio
        _pictureHost.Visibility = ShowPicture && !_audioOnly ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetButtons(params Button[] buttons)
    {
        _buttons.Children.Clear();
        foreach (var b in buttons) { b.Margin = new Thickness(6, 0, 0, 0); _buttons.Children.Add(b); }
    }

    private static Button Btn(string text, bool primary, Action click)
    {
        var b = new Button { Content = text, Style = (Style)Application.Current.Resources[primary ? "AccentButton" : "SecondaryButton"], IsDefault = primary };
        b.Click += (_, _) => click();
        return b;
    }

    private void ShowCancel() => SetButtons(Btn("Hide", false, Close), Btn("Cancel render", false, () => _cancel()));

    /// <summary>A new job started.</summary>
    public void Begin(ExportJob job, int queued)
    {
        _output = null;
        _audioOnly = !job.Profile.HasVideo;
        UpdatePictureVisibility();
        _file.Text = Path.GetFileName(job.OutputPath);
        _sub.Text = job.Profile.Name + (queued > 0 ? $" · {queued} more queued" : "");
        _bar.Value = 0;
        _percent.Text = "0%";
        _stage.Text = "Starting…";
        foreach (var v in _values.Values) v.Text = "—";
        _picture.Source = null;
        _pictureNote.Text = "";
        Title = "Rendering — BadCUT";
        ShowCancel();
    }

    public void Report(ExportProgress p)
    {
        _bar.Value = p.Fraction;
        _percent.Text = $"{p.Fraction * 100:0}%";
        _stage.Text = p.Stage;
        Title = $"{p.Fraction * 100:0}% · Rendering — BadCUT";
        if (p.Encoder is { Length: > 0 } enc) _sub.Text = _sub.Text.Split(" · ")[0] + " · " + enc;
        if (p.Stats is not { } s) return;
        Set("Elapsed", Duration(s.Elapsed));
        Set("Time left", s.Remaining is { } r ? Duration(r) : "estimating…");
        Set("Finishes at", s.Remaining is { } r2 ? DateTime.Now.Add(r2).ToString("HH:mm:ss", CultureInfo.CurrentCulture) : "—");
        Set("Speed", s.Speed > 0 ? $"{s.Speed:0.00}× real time" : "—");
        Set("Frame", s.TotalFrames > 0 ? $"{s.Frame:N0} / {s.TotalFrames:N0}" : "audio only");
        Set("Average fps", s.TotalFrames > 0 ? $"{s.AverageFps:0.0}" : "—");
        Set("Rendered", $"{Duration(TimeSpan.FromSeconds(s.OutSeconds))} / {Duration(TimeSpan.FromSeconds(s.TotalSeconds))}");
        Set("fps right now", s.TotalFrames > 0 && s.CurrentFps > 0 ? $"{s.CurrentFps:0.0}" : "—");
        Set("File size", Size(s.SizeBytes));
        Set("Bitrate", s.BitrateKbps > 0 ? $"{s.BitrateKbps / 1000:0.00} Mbit/s" : "—");
        Set("Final size ≈", s.ProjectedSizeBytes is { } ps ? Size(ps) : "—");
        Set("Dup / dropped", $"{s.DuplicatedFrames} / {s.DroppedFrames}");
    }

    /// <summary>The live picture (null + note when it can't be drawn).</summary>
    public void SetPicture(ImageSource? image, string note = "")
    {
        if (image != null) _picture.Source = image;
        _pictureNote.Text = image == null ? note : "";
    }

    public void Finish(ExportResult r)
    {
        _stage.Text = "";
        if (r.Cancelled)
        {
            _percent.Text = "Cancelled";
            Title = "Cancelled — BadCUT";
            _sub.Text = "No partial file was left behind.";
            SetButtons(Btn("Close", true, Close));
            return;
        }
        if (!r.Success)
        {
            _percent.Text = "Failed";
            Title = "Render failed — BadCUT";
            _sub.Text = r.Error ?? "";
            _sub.TextWrapping = TextWrapping.Wrap;
            SetButtons(Btn("Open log", false, () => Open(r.LogPath)), Btn("Close", true, Close));
            return;
        }
        _output = r.OutputPath;
        _bar.Value = 1;
        _percent.Text = "Done";
        Title = "Done — BadCUT";
        Set("Elapsed", Duration(r.Elapsed));
        Set("Time left", "0:00");
        Set("Finishes at", DateTime.Now.ToString("HH:mm:ss", CultureInfo.CurrentCulture));
        if (_output != null && File.Exists(_output)) Set("Final size ≈", Size(new FileInfo(_output).Length));
        var notes = r.Notes.Concat(r.Warnings).ToList();
        _sub.Text = r.EncoderDescription + (notes.Count > 0 ? " · " + string.Join(" · ", notes) : "");
        _sub.TextWrapping = TextWrapping.Wrap;
        SetButtons(
            Btn("Show in Explorer", false, () => Process.Start("explorer.exe", $"/select,\"{_output}\"")),
            Btn("Play", false, () => Open(_output)),
            Btn("Close", true, Close));
    }

    private void Set(string key, string text) => _values[key].Text = text;

    private static void Open(string? path)
    {
        if (path == null) return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { /* no player / gone */ }
    }

    private static string Duration(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private static string Size(long bytes) => bytes <= 0 ? "—"
        : bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.00} GB"
        : bytes >= 1L << 20 ? $"{bytes / (double)(1L << 20):0.0} MB"
        : $"{bytes / 1024.0:0} KB";
}
