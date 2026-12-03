using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using BadCut.App.Services;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Media;

namespace BadCut.App.Dialogs;

/// <summary>
/// Export settings. Only shows codecs that fit the chosen container, reports which encoder will
/// ACTUALLY be used (with the fallback reason), estimates size, and never silently overwrites.
/// </summary>
public sealed class ExportDialog : DialogBase
{
    private readonly EditorSession _s;
    private readonly AppSettings _settings;
    private ExportProfile _p;
    private readonly ComboBox _preset = new(), _container = new(), _codec = new(), _rate = new(), _audio = new(), _range = new(), _fps = new(), _loudness = new();
    private readonly ComboBox _files = new()
    {
        ItemsSource = new[] { "One mixed file", "One file per audio track (stems)", "Mixed file + stems" }, SelectedIndex = 0,
        ToolTip = "Stems: each audio track on its own (with its fades, gains and pan), so they add up to the mix. Loudness normalization applies to the mixed file only.",
    };
    private readonly CheckBox _hw = new() { Content = "Prefer hardware encoder (NVENC / AMF / Quick Sync)" };
    private readonly CheckBox _overwrite = new() { Content = "Overwrite if the file exists" };
    private readonly CheckBox _limit = new()
    {
        Content = "Limit peaks to reach the target (up to 6 dB)",
        ToolTip = "If the mix's peaks are too loud to reach the target, gently limit them instead of stopping short.\n" +
                  "Never more than 6 dB: beyond that it would audibly squash the mix, so BadCUT stops short and says so.\n" +
                  "The export report shows how much limiting was applied.",
    };
    private readonly TextBox _w = new(), _h = new(), _quality = new(), _bitrate = new(), _target = new(), _abitrate = new(), _path = new();
    // Advanced (Vegas's "Customize template")
    private readonly ComboBox _speed = new() { ToolTip = "Slower = smaller file at the same quality (or better quality at the same size). Hardware encoders map it to their own scale." };
    private readonly TextBox _maxBitrate = new() { ToolTip = "Peak bitrate for busy scenes (VBR). 0 = the same as the average (near-constant bitrate)." };
    private readonly CheckBox _twoPass = new() { Content = "Two-pass (slower, better)", ToolTip = "Bitrate / Target size only. The encoder looks at the whole video first, then spends the bitrate where it's needed; target sizes land much closer." };
    private readonly TextBox _gop = new() { ToolTip = "A full picture every this many seconds. Shorter = faster seeking in players and editors, slightly bigger file." };
    private readonly ComboBox _depth = new() { ItemsSource = new[] { "8-bit (plays everywhere)", "10-bit (smoother gradients, less banding)" } };
    private readonly ComboBox _sampleRate = new() { ItemsSource = new[] { "48 kHz (video standard)", "44.1 kHz (music / CD)" } };
    private readonly ComboBox _channels = new() { ItemsSource = new[] { "Stereo", "Mono" } };
    private readonly UserPresetStore _userPresets = new(Path.Combine(AppSettings.Folder, "export-presets.json"));
    private const string Mine = "★ ";
    private readonly TextBlock _encoderInfo = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
    private readonly TextBlock _estimate = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5 };
    private IReadOnlyList<EncoderStatus>? _caps;
    private bool _loading;
    private List<ExportJob>? _jobs;

    private ExportDialog(Window owner, EditorSession s, AppSettings settings) : base(owner, "Export", 620)
    {
        _s = s;
        _settings = settings;
        _p = (FindPreset(settings.LastExportPreset) ?? ExportPresets.All[0]).Clone();
        // The settings scroll; Render / Cancel stay pinned below them, so they never fall off a small screen.
        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 6) };
        var scroll = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var outer = new DockPanel();
        Content = outer;
        // Stay inside the monitor the dialog is on (sizes and scaling differ per monitor): cap the height to its
        // work area and pull the window up when it grows (opening Advanced).
        void FitToScreen()
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero) return;
            var wa = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
            var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
            double top = wa.Top / dpi.DpiScaleY, bottom = wa.Bottom / dpi.DpiScaleY;
            MaxHeight = Math.Max(300, bottom - top - 16);
            if (Top + ActualHeight > bottom - 8) Top = Math.Max(top + 8, bottom - 8 - ActualHeight);
        }
        SourceInitialized += (_, _) => FitToScreen();
        SizeChanged += (_, _) => FitToScreen();

        Grid Form()
        {
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            root.Children.Add(g);
            return g;
        }
        void Row(Grid g, string label, UIElement e)
        {
            int r = g.RowDefinitions.Count;
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)Application.Current.Resources["TextDim"], Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetRow(l, r);
            Grid.SetRow(e, r);
            Grid.SetColumn(e, 1);
            ((FrameworkElement)e).Margin = new Thickness(0, 3, 0, 3);
            g.Children.Add(l);
            g.Children.Add(e);
        }
        StackPanel Pair(UIElement a, string mid, UIElement b)
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            ((FrameworkElement)a).Width = 90; ((FrameworkElement)b).Width = 90;
            sp.Children.Add(a);
            sp.Children.Add(new TextBlock { Text = mid, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(b);
            return sp;
        }
        void Header(string t) => root.Children.Add(new TextBlock { Text = t, Style = (Style)Application.Current.Resources["SectionHeader"] });

        Header("Preset");
        var g0 = Form();
        var presetRow = new DockPanel();
        var savePreset = new Button { Content = "Save as template…", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0), ToolTip = "Keep these settings as your own template" };
        var deletePreset = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0), ToolTip = "Delete this template of yours" };
        DockPanel.SetDock(deletePreset, Dock.Right); DockPanel.SetDock(savePreset, Dock.Right);
        presetRow.Children.Add(deletePreset); presetRow.Children.Add(savePreset); presetRow.Children.Add(_preset);
        FillPresets(_p.Name);
        Row(g0, "Preset", presetRow);
        savePreset.Click += (_, _) =>
        {
            ReadForm();
            string suggested = _p.Name.StartsWith("Custom") || ExportPresets.All.Any(x => x.Name == _p.Name) ? _p.Name + " (mine)" : _p.Name;
            var name = InputDialog.Ask(this, "Save as template", "Name for these export settings:", suggested);
            if (string.IsNullOrWhiteSpace(name)) return;
            string saved = _userPresets.Save(_p, name);
            _p.Name = saved;
            FillPresets(saved);
        };
        deletePreset.Click += (_, _) =>
        {
            if (_preset.SelectedItem is not string item || !item.StartsWith(Mine)) return;
            string name = item[Mine.Length..];
            if (MessageBox.Show(this, $"Delete your template \"{name}\"?", "Export", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _userPresets.Delete(name);
            FillPresets(ExportPresets.All[0].Name);
        };
        _preset.SelectionChanged += (_, _) => deletePreset.IsEnabled = _preset.SelectedItem is string it && it.StartsWith(Mine);
        deletePreset.IsEnabled = _preset.SelectedItem is string first && first.StartsWith(Mine);

        Header("Video");
        var g1 = Form();
        Row(g1, "Container", _container);
        Row(g1, "Video codec", _codec);
        Row(g1, "Encoder", _hw);
        Row(g1, "", _encoderInfo);
        Row(g1, "Resolution", Pair(_w, "×", _h));
        _fps.ItemsSource = new[] { "Project rate" }.Concat(FrameRates.Common.Select(FrameRates.Describe)).ToList();
        Row(g1, "Frame rate", _fps);
        _rate.ItemsSource = Enum.GetValues<RateControl>();
        Row(g1, "Rate control", _rate);
        Row(g1, "Quality (0–51, lower = better)", _quality);
        Row(g1, "Bitrate (kbps)", _bitrate);
        Row(g1, "Target size (MB)", _target);

        Header("Audio");
        var g2 = Form();
        Row(g2, "Audio codec", _audio);
        Row(g2, "Bitrate (kbps)", _abitrate);
        _loudness.ItemsSource = new[] { "Off (keep mix as is)" }.Concat(LoudnessTarget.Common.Select(t => t.Name)).ToList();
        _loudness.SelectedIndex = 0;
        _loudness.ToolTip = "Measures the mix (EBU R128 / BS.1770) and adjusts the overall level to the target. Never pushes true peak above the target's ceiling.";
        Row(g2, "Loudness", _loudness);
        Row(g2, "", _limit);

        var advanced = new Expander
        {
            Header = new TextBlock { Text = "Advanced: speed, bitrate peaks, two-pass, keyframes, colour depth, audio format", Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Text"] },
            Foreground = (System.Windows.Media.Brush)Application.Current.Resources["Text"],
            Margin = new Thickness(0, 10, 0, 0), IsExpanded = false,
        };
        var adv = new Grid();
        adv.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        adv.ColumnDefinitions.Add(new ColumnDefinition());
        advanced.Content = adv;
        root.Children.Add(advanced);
        _speed.ItemsSource = ExportProfile.SpeedPresets.Select((n, i) => i == 0 ? $"{n} (fastest, biggest)" : i == ExportProfile.SpeedPresets.Count - 1 ? $"{n} (slowest, smallest)" : n).ToList();
        Row(adv, "Encoder speed", _speed);
        Row(adv, "Max bitrate (kbps)", _maxBitrate);
        Row(adv, "", _twoPass);
        Row(adv, "Keyframe every (s)", _gop);
        Row(adv, "Colour depth", _depth);
        Row(adv, "Sample rate", _sampleRate);
        Row(adv, "Channels", _channels);

        Header("Output");
        var g3 = Form();
        bool hasLoop = s.Sequence.LoopEnd > s.Sequence.LoopStart;
        var ranges = new List<string> { "Entire timeline" };
        if (hasLoop) ranges.Add($"Selection ({Timecode.Format(s.Sequence.LoopStart!.Value, s.Fps)} – {Timecode.Format(s.Sequence.LoopEnd!.Value, s.Fps)})");
        if (s.Sequence.Regions.Count > 0) ranges.Add($"Each named region ({s.Sequence.Regions.Count} files)");
        _range.ItemsSource = ranges;
        _range.SelectedIndex = hasLoop ? 1 : 0;                         // Vegas: a time selection renders just that
        Row(g3, "Range", _range);
        Row(g3, "Audio files", _files);
        var pathRow = new DockPanel();
        var browse = new Button { Content = "Browse…", Style = (Style)Application.Current.Resources["SecondaryButton"], Margin = new Thickness(6, 0, 0, 0) };
        DockPanel.SetDock(browse, Dock.Right);
        pathRow.Children.Add(browse);
        pathRow.Children.Add(_path);
        Row(g3, "File", pathRow);
        Row(g3, "", _overwrite);
        Row(g3, "Estimate", _estimate);

        var go = Primary("Render");
        var cancel = Secondary("Cancel");
        var buttons = Buttons(cancel, go);
        buttons.Margin = new Thickness(18, 8, 18, 14);
        DockPanel.SetDock(buttons, Dock.Bottom);
        outer.Children.Add(buttons);
        outer.Children.Add(scroll);

        string folder = Directory.Exists(settings.LastExportFolder) ? settings.LastExportFolder
            : s.ProjectPath != null ? Path.GetDirectoryName(s.ProjectPath)! : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        _path.Text = Path.Combine(folder, ProjectIO.MediaCollector.SafeFileName(s.Project.Name) + _p.Extension);

        _preset.SelectionChanged += (_, _) => { if (!_filling && _preset.SelectedItem is string n && FindPreset(n.StartsWith(Mine) ? n[Mine.Length..] : n) is { } found) { _p = found.Clone(); LoadProfile(); } };
        _container.SelectionChanged += (_, _) => { if (_loading || _container.SelectedItem is not ContainerFormat c) return; _p.Container = c; FillCompatible(); UpdatePathExtension(); Update(); };
        // Picking a target sets the limiter to that target's default (on for streaming, off for broadcast).
        _loudness.SelectionChanged += (_, _) => { if (!_loading && _loudness.SelectedIndex > 0) _limit.IsChecked = LoudnessTarget.Common[_loudness.SelectedIndex - 1].LimitByDefault; };
        foreach (var cb in new[] { _codec, _rate, _audio, _fps, _range, _loudness, _files }) cb.SelectionChanged += (_, _) => { if (!_loading) { ReadForm(); Update(); } };
        _limit.Click += (_, _) => { ReadForm(); Update(); };
        foreach (var cb in new[] { _speed, _depth, _sampleRate, _channels }) cb.SelectionChanged += (_, _) => { if (!_loading) { ReadForm(); Update(); } };
        _twoPass.Click += (_, _) => { ReadForm(); Update(); };
        foreach (var tb in new[] { _maxBitrate, _gop }) tb.LostFocus += (_, _) => { ReadForm(); Update(); };
        foreach (var tb in new[] { _w, _h, _quality, _bitrate, _target, _abitrate }) tb.TextChanged += (_, _) => { if (!_loading) { ReadForm(); Update(); } };
        _hw.Click += (_, _) => { ReadForm(); Update(); };
        browse.Click += (_, _) =>
        {
            var dlg = new SaveFileDialog { FileName = Path.GetFileName(_path.Text), InitialDirectory = Path.GetDirectoryName(_path.Text), Filter = $"{_p.Container}|*{_p.Extension}" };
            if (dlg.ShowDialog(this) == true) _path.Text = dlg.FileName;
        };
        go.Click += (_, _) => Go();
        LoadProfile();
        _ = LoadCapsAsync();
    }

    private async Task LoadCapsAsync()
    {
        _encoderInfo.Text = "Checking which encoders work on this PC…";
        if (_s.Tools == null) return;
        _caps = await EncoderCapabilities.DetectAsync(_s.Tools);
        Update();
    }

    private bool _filling;

    /// <summary>A built-in preset or one of your templates, by name.</summary>
    private ExportProfile? FindPreset(string? name) =>
        name == null ? null : ExportPresets.All.FirstOrDefault(x => x.Name == name) ?? _userPresets.Load().FirstOrDefault(x => x.Name == name);

    /// <summary>Built-ins first, then your templates (★), selecting <paramref name="select"/>.</summary>
    private void FillPresets(string select)
    {
        _filling = true;
        var mine = _userPresets.Load().Select(p => Mine + p.Name).ToList();
        _preset.ItemsSource = ExportPresets.All.Select(x => x.Name).Concat(mine).ToList();
        _preset.SelectedItem = mine.Contains(Mine + select) ? Mine + select : select;
        _filling = false;
        if (_preset.SelectedItem is string it && FindPreset(it.StartsWith(Mine) ? it[Mine.Length..] : it) is { } p && p.Name != _p.Name) { _p = p.Clone(); LoadProfile(); }
    }

    private void LoadProfile()
    {
        _loading = true;
        _container.ItemsSource = Enum.GetValues<ContainerFormat>();
        _container.SelectedItem = _p.Container;
        FillCompatible();
        _hw.IsChecked = _p.PreferHardware;
        _w.Text = (_p.Width > 0 ? _p.Width : _s.Project.Settings.Width).ToString();
        _h.Text = (_p.Height > 0 ? _p.Height : _s.Project.Settings.Height).ToString();
        _fps.SelectedIndex = _p.FrameRate != null && Rational.TryParse(_p.FrameRate, out var r) ? Array.IndexOf(FrameRates.Common, FrameRates.FromApproximate(r.ToDouble())) + 1 : 0;
        if (_fps.SelectedIndex < 0) _fps.SelectedIndex = 0;
        _rate.SelectedItem = _p.RateControl;
        _quality.Text = _p.Quality.ToString();
        _bitrate.Text = _p.VideoBitrateKbps.ToString();
        _target.Text = _p.TargetSizeMB.ToString(CultureInfo.InvariantCulture);
        _abitrate.Text = _p.AudioBitrateKbps.ToString();
        _speed.SelectedIndex = Math.Max(0, ExportProfile.SpeedPresets.ToList().IndexOf(_p.Preset) is var si && si >= 0 ? si : 5);
        _maxBitrate.Text = _p.MaxBitrateKbps.ToString();
        _twoPass.IsChecked = _p.TwoPass;
        _gop.Text = _p.KeyframeIntervalSeconds.ToString("0.##", CultureInfo.InvariantCulture);
        _depth.SelectedIndex = _p.TenBit ? 1 : 0;
        _sampleRate.SelectedIndex = _p.SampleRate == 44100 ? 1 : 0;
        _channels.SelectedIndex = _p.AudioChannels == 1 ? 1 : 0;
        int lufs = _p.NormalizeLufs is double l ? LoudnessTarget.Common.ToList().FindIndex(t => Math.Abs(t.Lufs - l) < 0.01) : -1;
        _loudness.SelectedIndex = lufs + 1;
        _limit.IsChecked = _p.LimitPeaks;
        _loading = false;
        UpdatePathExtension();
        Update();
    }

    private void FillCompatible()
    {
        bool was = _loading;
        _loading = true;
        var codecs = ExportProfile.CompatibleVideoCodecs(_p.Container);
        _codec.ItemsSource = codecs;
        _codec.SelectedItem = codecs.Contains(_p.VideoCodec) ? _p.VideoCodec : codecs.FirstOrDefault();
        _codec.IsEnabled = codecs.Count > 0;
        var audio = ExportProfile.CompatibleAudioCodecs(_p.Container);
        _audio.ItemsSource = audio;
        _audio.SelectedItem = audio.Contains(_p.AudioCodec) ? _p.AudioCodec : audio.FirstOrDefault();
        _loading = was;
        ReadForm();
    }

    private void UpdatePathExtension()
    {
        if (_path.Text.Length > 0) _path.Text = Path.ChangeExtension(_path.Text, _p.Extension);
    }

    private void ReadForm()
    {
        if (_codec.SelectedItem is VideoCodecFamily vc) _p.VideoCodec = vc;
        if (_audio.SelectedItem is AudioCodec ac) _p.AudioCodec = ac;
        if (_rate.SelectedItem is RateControl rc) _p.RateControl = rc;
        _p.PreferHardware = _hw.IsChecked == true;
        if (int.TryParse(_w.Text, out var w)) _p.Width = w;
        if (int.TryParse(_h.Text, out var h)) _p.Height = h;
        if (int.TryParse(_quality.Text, out var q)) _p.Quality = Math.Clamp(q, 0, 51);
        if (int.TryParse(_bitrate.Text, out var b)) _p.VideoBitrateKbps = Math.Max(100, b);
        if (double.TryParse(_target.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var t)) _p.TargetSizeMB = Math.Max(0.5, t);
        if (int.TryParse(_abitrate.Text, out var ab)) _p.AudioBitrateKbps = Math.Clamp(ab, 32, 512);
        _p.FrameRate = _fps.SelectedIndex > 0 ? FrameRates.Common[_fps.SelectedIndex - 1].ToString() : null;
        if (_speed.SelectedIndex >= 0) _p.Preset = ExportProfile.SpeedPresets[_speed.SelectedIndex];
        if (int.TryParse(_maxBitrate.Text, out var mb)) _p.MaxBitrateKbps = Math.Max(0, mb);
        _p.TwoPass = _twoPass.IsChecked == true;
        if (double.TryParse(_gop.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var gop)) _p.KeyframeIntervalSeconds = Math.Clamp(gop, 0.1, 60);
        if (_p.PixelFormat is "yuv420p" or "yuv420p10le") _p.PixelFormat = _depth.SelectedIndex == 1 ? "yuv420p10le" : "yuv420p";
        _p.SampleRate = _sampleRate.SelectedIndex == 1 ? 44100 : 48000;
        _p.AudioChannels = _channels.SelectedIndex == 1 ? 1 : 2;
        if (_loudness.SelectedIndex > 0)
        {
            var target = LoudnessTarget.Common[_loudness.SelectedIndex - 1];
            _p.NormalizeLufs = target.Lufs;
            _p.TruePeakCeiling = target.TruePeakCeiling;
            _p.LimitPeaks = _limit.IsChecked == true;
        }
        else { _p.NormalizeLufs = null; _p.LimitPeaks = false; }
    }

    private (long Start, long End) Range() =>
        _range.SelectedIndex == 1 && _s.Sequence.LoopEnd > _s.Sequence.LoopStart ? (_s.Sequence.LoopStart!.Value, _s.Sequence.LoopEnd!.Value) : (0, _s.Sequence.Duration);

    private void Update()
    {
        bool video = _p.HasVideo;
        foreach (var c in new UIElement[] { _codec, _hw, _w, _h, _fps, _rate, _quality, _bitrate, _target }) c.IsEnabled = video;
        _quality.IsEnabled = video && _p.RateControl == RateControl.Quality;
        bool lossy = video && _p.VideoCodec is VideoCodecFamily.H264 or VideoCodecFamily.Hevc or VideoCodecFamily.Av1 or VideoCodecFamily.Vp9;
        _speed.IsEnabled = lossy;
        _maxBitrate.IsEnabled = lossy && _p.RateControl == RateControl.Bitrate;
        _twoPass.IsEnabled = lossy && _p.RateControl != RateControl.Quality;
        _gop.IsEnabled = lossy;
        _depth.IsEnabled = lossy && _p.PixelFormat is "yuv420p" or "yuv420p10le";
        _sampleRate.IsEnabled = _channels.IsEnabled = _p.HasAudio;
        _bitrate.IsEnabled = video && _p.RateControl == RateControl.Bitrate;
        _target.IsEnabled = video && _p.RateControl == RateControl.TargetSize;
        _abitrate.IsEnabled = _p.AudioCodec is AudioCodec.Aac or AudioCodec.Opus or AudioCodec.Mp3;
        _loudness.IsEnabled = _p.HasAudio;
        _files.IsEnabled = !video && _p.HasAudio;                       // stems: audio-only formats
        if (!_files.IsEnabled) _files.SelectedIndex = 0;
        _limit.IsEnabled = _p.HasAudio && _loudness.SelectedIndex > 0;

        if (!video) _encoderInfo.Text = "Audio only.";
        else if (_caps == null) _encoderInfo.Text = "Checking which encoders work on this PC…";
        else
        {
            var (enc, why) = EncoderCapabilities.Choose(_caps, _p.VideoCodec, _p.PreferHardware);
            _encoderInfo.Text = (enc == null ? "✗ " : "✓ ") + why;
            _encoderInfo.Foreground = (System.Windows.Media.Brush)Application.Current.Resources[enc == null ? "Bad" : enc.IsHardware ? "Good" : "TextDim"];
        }

        var (a, b) = Range();
        double sec = Flicks.ToSeconds(b - a);
        double audioKbps = _p.AudioCodec switch { AudioCodec.Pcm => _p.SampleRate * 16 * 2 / 1000.0, AudioCodec.Flac => 900, AudioCodec.None => 0, _ => _p.AudioBitrateKbps };
        string est;
        if (!video) est = $"≈ {sec * audioKbps / 8 / 1024:0.#} MB ({sec:0.0} s)";
        else if (_p.RateControl == RateControl.Bitrate) est = $"≈ {sec * (_p.VideoBitrateKbps + audioKbps) / 8 / 1024:0.#} MB ({sec:0.0} s)";
        else if (_p.RateControl == RateControl.TargetSize) est = $"≈ {_p.TargetSizeMB:0.#} MB target (single pass, may vary a little)";
        else
        {
            // Quality mode: genuinely unknowable up front; give a wide, clearly-labelled ballpark.
            double pixels = Math.Max(1, _p.Width) * Math.Max(1, _p.Height);
            double fps = _p.FrameRate != null && Rational.TryParse(_p.FrameRate, out var r) ? r.ToDouble() : _s.Fps.ToDouble();
            double bpp = _p.VideoCodec switch { VideoCodecFamily.ProRes => 1.6, VideoCodecFamily.Dnxhr => 1.2, VideoCodecFamily.Ffv1 => 4, VideoCodecFamily.Png => 6, VideoCodecFamily.Hevc or VideoCodecFamily.Av1 => 0.05, _ => 0.08 } * Math.Pow(2, (20 - _p.Quality) / 6.0);
            double mb = sec * (pixels * fps * bpp / 1000 + audioKbps) / 8 / 1024;
            est = $"very rough ≈ {mb * 0.5:0} – {mb * 1.5:0} MB (quality-based encoding: real size depends on the footage)";
        }
        _estimate.Text = est;
    }

    private void Go()
    {
        ReadForm();
        if (_p.HasVideo && _caps != null && EncoderCapabilities.Choose(_caps, _p.VideoCodec, _p.PreferHardware).Encoder == null)
        {
            MessageBox.Show(this, "No working encoder for this codec on this PC. Choose another codec or container.", "Export", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        string path = _path.Text.Trim();
        if (path.Length == 0 || Path.GetDirectoryName(path) is not string dir || dir.Length == 0)
        {
            MessageBox.Show(this, "Choose where to save the file.", "Export");
            return;
        }
        var jobs = new List<ExportJob>();
        if (_range.SelectedIndex == 2 || (_range.SelectedIndex == 1 && !(_s.Sequence.LoopEnd > _s.Sequence.LoopStart)))
        {
            foreach (var r in _s.Sequence.Regions.Where(r => r.End > r.Start))
            {
                string file = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + " - " + ProjectIO.MediaCollector.SafeFileName(r.Name) + _p.Extension);
                jobs.Add(new ExportJob(_s.Project, _s.Sequence.Id, _p, file, r.Start, r.End) { AllowOverwrite = _overwrite.IsChecked == true });
            }
        }
        else
        {
            var (a, b) = Range();
            jobs.Add(new ExportJob(_s.Project, _s.Sequence.Id, _p, path, a, b) { AllowOverwrite = _overwrite.IsChecked == true });
        }
        if (_files.IsEnabled && _files.SelectedIndex > 0)
        {
            var mode = (AudioFiles)_files.SelectedIndex;
            jobs = jobs.SelectMany(j => Stems.Expand(_s.Project, j, mode)).ToList();
            if (jobs.Count == 0) { MessageBox.Show(this, "No audio track has a clip in this range.", "Export"); return; }
        }
        var existing = jobs.Where(j => File.Exists(Path.ChangeExtension(j.OutputPath, _p.Extension))).ToList();
        if (existing.Count > 0 && _overwrite.IsChecked != true)
        {
            if (MessageBox.Show(this, $"{Path.GetFileName(existing[0].OutputPath)}{(existing.Count > 1 ? $" and {existing.Count - 1} more" : "")} already exist(s). Overwrite?", "Export",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
            jobs = jobs.Select(j => new ExportJob(j.Snapshot, j.SequenceId, j.Profile, j.OutputPath, j.RangeStart, j.RangeEnd) { AllowOverwrite = true }).ToList();
        }
        _settings.LastExportFolder = dir;
        _settings.LastExportPreset = _preset.SelectedItem is string sel ? (sel.StartsWith(Mine) ? sel[Mine.Length..] : sel) : _settings.LastExportPreset;
        _settings.Save();
        _jobs = jobs;
        DialogResult = true;
    }

    public static List<ExportJob>? Show(Window owner, EditorSession s, AppSettings settings)
    {
        var d = new ExportDialog(owner, s, settings);
        return d.ShowDialog() == true ? d._jobs : null;
    }
}
