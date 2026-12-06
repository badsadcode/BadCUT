using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using BadCut.App.Services;
using BadCut.Core.Model;
using Track = BadCut.Core.Model.Track;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.App.Controls;

/// <summary>
/// Context-sensitive inspector: clip (transform, playback, colour, audio, fades, title), track, or project.
/// Slider drags are one undo transaction; typing a value is one step. With keyframes present, edits
/// set a keyframe at the playhead (standard NLE behaviour).
/// </summary>
public sealed class InspectorPanel : ScrollViewer
{
    private readonly StackPanel _root = new() { Margin = new Thickness(12, 6, 12, 16) };
    /// <summary>Where rows go: the current section's foldable body (or the top of the panel before any section).</summary>
    private Panel _body;
    private EditorSession _s = null!;
    private AssetService _assets = null!;
    private readonly List<Action> _refreshers = [];
    private string _structureKey = "";
    private bool _editing;

    public InspectorPanel()
    {
        Content = _root;
        _body = _root;
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        // The wheel always scrolls the panel: sliders, number boxes and combo boxes inside used to swallow it (so the
        // panel hardly moved), and a wheel that changes values while you scroll past them is a trap anyway.
        PreviewMouseWheel += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<ComboBox>(d) is { IsDropDownOpen: true }) return;
            ScrollToVerticalOffset(VerticalOffset - e.Delta);
            e.Handled = true;
        };
    }

    private static T? FindAncestor<T>(DependencyObject d) where T : DependencyObject
    {
        for (var x = d; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is T t) return t;
        return null;
    }

    /// <summary>The "Pan/Crop…" button was pressed for this clip.</summary>
    public event Action<Guid>? PanCropRequested;

    public void Attach(EditorSession s, AssetService assets)
    {
        _s = s;
        _assets = assets;
        s.SelectionChanged += Rebuild;
        s.ActiveMaskChanged += () => { if (!_editing) Rebuild(); };
        s.ProjectChanged += () => { if (!_editing) Refresh(); };
        s.PlayheadChanged += () => { if (!_editing) Refresh(); };
        Rebuild();
    }

    private string CurrentKey()
    {
        var c = _s.PrimaryClip;
        if (c != null) return $"clip:{c.Id}:{c.MaskTarget}:{string.Join(",", c.Masks.Select(m => $"{m.Id:N}{m.Kind}{m.Enabled}{m.Invert}{m.Combine}{m.Name}"))}:{_s.ActiveMask}:{c.Kind}:{_s.Sequence.FindTrackOf(c)?.Kind}:{string.Join(",", c.Effects.Select(e => $"{e.Id:N}{e.Enabled}{e.File}"))}:{c.FadeInCurve}{c.FadeOutCurve}{c.FadeCurve}:{(c.Title is { } tt ? $"{tt.Color2 != null}{tt.OutlineWidth > 0}{tt.Shadow}{tt.GlowColor != null}{tt.BackgroundColor != null}{tt.Bold}{tt.Italic}{tt.Align}{tt.Color}{tt.Color2}{tt.OutlineColor}{tt.ShadowColor}{tt.GlowColor}{tt.BackgroundColor}" : "")}";
        if (_s.SelectedTrackId is Guid t && _s.Sequence.FindTrack(t) is { } tr)
            return $"track:{t}:{tr.Kind}:{tr.Color}:{string.Join(",", tr.FxHost?.Effects.Select(e => $"{e.Id:N}{e.Enabled}{e.File}") ?? [])}";
        return "project";
    }

    private void Refresh()
    {
        if (CurrentKey() != _structureKey) { Rebuild(); return; }
        foreach (var r in _refreshers) r();
    }

    private void Rebuild()
    {
        _root.Children.Clear();
        _body = _root;
        _refreshers.Clear();
        _structureKey = CurrentKey();
        var clip = _s.PrimaryClip;
        if (clip != null) BuildClip(clip);
        else if (_s.SelectedTrackId is Guid tid && _s.Sequence.FindTrack(tid) is { } track) BuildTrack(track);
        else BuildProject();
    }

    // ------------------------------------------------------------------ builders
    private void BuildClip(Clip clip)
    {
        Guid id = clip.Id;
        var track = _s.Sequence.FindTrackOf(clip)!;
        var media = _s.Project.FindMedia(clip.MediaId);

        // Header: thumbnail + name + media summary
        var header = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        header.ColumnDefinitions.Add(new ColumnDefinition());
        var img = new Image { Width = 64, Height = 36, Stretch = Stretch.UniformToFill, Margin = new Thickness(0, 0, 8, 0) };
        if (media != null) img.Source = _assets.Thumbnail(media, clip.SourceIn);
        header.Children.Add(new Border { Child = img, CornerRadius = new CornerRadius(4), Background = Res("Bg3"), Width = 64, Height = 36, HorizontalAlignment = HorizontalAlignment.Left, ClipToBounds = true });
        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameBox = new TextBox { Text = clip.Name, FontWeight = FontWeights.SemiBold, Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0) };
        nameBox.LostFocus += (_, _) => { if (nameBox.Text != Get(id)?.Name) _s.Execute("Rename clip", p => C(p, id).Name = nameBox.Text); };
        nameBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) Keyboard.ClearFocus(); };
        info.Children.Add(nameBox);
        string summary = clip.Kind switch
        {
            ClipKind.Title => "Title",
            ClipKind.SolidColor => "Solid colour",
            _ => media == null ? "Media not found" : media.Summary + "   " + Timecode.Format(media.Duration, media.FrameRate),
        };
        info.Children.Add(new TextBlock { Text = summary, Style = (Style)FindResource("Dim"), FontSize = 11 });
        Grid.SetColumn(info, 1);
        header.Children.Add(info);
        _body.Children.Add(header);
        if (media is { IsMissing: true }) _body.Children.Add(Note($"⚠ Missing file: {media.Path}\nUse File › Relink Missing Media…", "Bad"));
        if (media is { IsVariableFrameRate: true }) _body.Children.Add(Note("Variable frame rate source — timestamps are respected, frames are conformed to the project rate on output.", "Warn"));
        if (media?.IsHdr == true) _body.Children.Add(Note("HDR source: HDR→SDR tone mapping is not implemented yet, so colours will look flat.", "Warn"));

        if (track.Kind == TrackKind.Video)
        {
            Section("Transform", () => _s.Execute("Reset transform", p => { foreach (var k in new[] { ParamIds.PositionX, ParamIds.PositionY, ParamIds.Scale, ParamIds.Rotation, ParamIds.Opacity }) C(p, id).Params.Remove(k); }));
            if (clip.Kind == ClipKind.Media)
            {
                var fitRow = Row("Framing");
                string Default() => $"Project default ({_s.Project.Settings.DefaultFit})";
                var options = new List<string> { Default(), "Fit: whole picture, bars", "Fill: cover frame, crop", "Blur: whole picture, blurred backdrop" };
                var fitBox = new ComboBox { ItemsSource = options, SelectedIndex = clip.Fit is FrameFit f ? (int)f + 1 : 0, ToolTip = "Fill crops the overflow; drag Position X/Y to choose which part shows (keyframes pan it). Blur fills the bars with a blurred copy of the clip." };
                fitBox.SelectionChanged += (_, _) =>
                {
                    FrameFit? v = fitBox.SelectedIndex <= 0 ? null : (FrameFit)(fitBox.SelectedIndex - 1);
                    if (fitBox.SelectedIndex >= 0 && Get(id)?.Fit != v)
                        _s.Execute(v == null ? "Framing: project default" : $"Framing: {v}", p => C(p, id).Fit = v);
                };
                fitRow.Children.Add(Place(fitBox, 1, 3));
            }
            foreach (var d in ParamIds.Video.Where(d => d.Group == "Transform")) ParamRow(id, d);
            if (clip.Kind == ClipKind.Media && media?.HasVideo == true)
            {
                var r = Cropping.At(clip, 0);
                var crop = new Button
                {
                    Content = Cropping.HasCrop(clip) ? $"Pan/Crop…  ({(Cropping.IsAnimated(clip) ? "animated" : $"{r.Width * 100:0}% × {r.Height * 100:0}%")})" : "Pan/Crop…",
                    Style = (Style)FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0),
                    ToolTip = "Crop the picture and pan/zoom across it (Ken Burns), with keyframes",
                };
                crop.Click += (_, _) => PanCropRequested?.Invoke(id);
                _body.Children.Add(crop);
            }
        }

        if (clip.Kind == ClipKind.Media && media?.Kind != MediaKind.Image)
        {
            Section("Playback", null);
            var speed = Row("Playback rate");
            var speedBox = NumberBox(clip.Speed.ToString("0.###", CultureInfo.InvariantCulture), v => _s.Execute("Playback rate", p =>
            {
                foreach (var c in EditOps.WithLinked(p.ActiveSequence, [C(p, id)])) EditOps.SetSpeed(p, c, v);
            }));
            speed.Children.Add(Place(speedBox, 1));
            _refreshers.Add(() => { if (!speedBox.IsKeyboardFocused) speedBox.Text = Get(id)?.Speed.ToString("0.###", CultureInfo.InvariantCulture) ?? ""; });
            var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(110, 2, 0, 4) };
            foreach (var v in new[] { 0.25, 0.5, 1.0, 1.5, 2.0, 4.0 })
            {
                var b = new Button { Content = $"{v}×", Padding = new Thickness(6, 1, 6, 1), MinHeight = 20, FontSize = 11, Margin = new Thickness(0, 0, 3, 0) };
                b.Click += (_, _) => _s.Execute($"Speed {v}×", p => { foreach (var c in EditOps.WithLinked(p.ActiveSequence, [C(p, id)])) EditOps.SetSpeed(p, c, v); });
                presets.Children.Add(b);
            }
            _body.Children.Add(presets);
            Check("Loop past end of media", () => Get(id)?.Loop ?? true, v => _s.Execute(v ? "Loop on" : "Loop off", p =>
            {
                foreach (var c in EditOps.WithLinked(p.ActiveSequence, [C(p, id)]))
                {
                    c.Loop = v;
                    if (!v && EditOps.SourceDurationOf(p, c) is long sd && c.SourceIn + c.SourceLength > sd) EditOps.TrimEnd(p, c, c.End);   // re-clamp
                }
            }));
            Check("Reverse", () => Get(id)?.Reverse ?? false, v => _s.Execute("Reverse", p => { foreach (var c in EditOps.WithLinked(p.ActiveSequence, [C(p, id)])) c.Reverse = v; }));
            if (media?.HasAudio == true)
                Check("Maintain pitch", () => Get(id)?.PreservePitch ?? true, v => _s.Execute("Maintain pitch", p => { foreach (var c in EditOps.WithLinked(p.ActiveSequence, [C(p, id)])) c.PreservePitch = v; }));
            _body.Children.Add(Note("Frame blending / optical-flow interpolation: not implemented yet (planned).", "TextFaint"));
        }

        if (track.Kind == TrackKind.Video && clip.Kind != ClipKind.Title)
        {
            Section("Color Grading", () => _s.Execute("Reset colour", p => { foreach (var d in ParamIds.Video.Where(d => d.Group == "Color Grading")) C(p, id).Params.Remove(d.Id); }));
            foreach (var d in ParamIds.Video.Where(d => d.Group == "Color Grading")) ParamRow(id, d);
        }

        if (track.Kind == TrackKind.Video && clip.Kind == ClipKind.Media) BuildWheels(id);

        if (track.Kind == TrackKind.Video && clip.Kind == ClipKind.Media && media?.HasVideo == true) BuildEffects(id, clip);
        if (track.Kind == TrackKind.Video && clip.Kind == ClipKind.Media && media?.HasVideo == true) BuildMasks(id, clip);
        if (track.Kind == TrackKind.Audio && clip.Kind == ClipKind.Media)
            BuildEffects(id, clip, "Audio effects", "Audio effects run on this clip's sound before its volume, fades and pan, in this order: what you hear is what you export.", audio: true);

        if (clip.Kind == ClipKind.Title) BuildTitle(id, clip);

        if (track.Kind == TrackKind.Audio)
        {
            Section("Audio", () => _s.Execute("Reset audio", p => { C(p, id).Params.Remove(ParamIds.Volume); C(p, id).Params.Remove(ParamIds.Pan); }));
            if (media != null && media.AudioStreamCount > 1)
            {
                var src = Row("Source track");
                var labels = Enumerable.Range(0, media.AudioStreamCount).Select(i => $"{i + 1}. {media.AudioStreamLabel(i)}").ToList();
                var streamBox = new ComboBox { ItemsSource = labels, SelectedIndex = Math.Clamp(clip.AudioStream, 0, labels.Count - 1) };
                streamBox.SelectionChanged += (_, _) =>
                {
                    int i = streamBox.SelectedIndex;
                    if (i < 0 || Get(id)?.AudioStream == i) return;
                    _s.Execute("Source audio track", p =>
                    {
                        var c = C(p, id);
                        // Keep the automatic "file · track" name in sync; leave user-renamed clips alone.
                        if (c.Name == $"{media.Name} · {media.AudioStreamLabel(c.AudioStream)}") c.Name = $"{media.Name} · {media.AudioStreamLabel(i)}";
                        c.AudioStream = i;
                    });
                };
                src.Children.Add(Place(streamBox, 1, 3));
            }
            foreach (var d in ParamIds.Audio) ParamRow(id, d);
        }

        // Keyframe lane: every animatable group of this clip on one strip (pick a row, + to animate it).
        var laneRows = KeyframeRowsFor(clip, track, media);
        if (laneRows.Count > 0)
        {
            Section("Keyframes", null);
            var lane = new KeyframeLane(_s, id, laneRows) { Margin = new Thickness(0, 2, 0, 6) };
            _refreshers.Add(lane.Refresh);
            _body.Children.Add(lane);
        }

        Section("Fades", null);
        SecondsRow("Fade in (s)", () => Get(id)?.FadeIn ?? 0, v => _s.Execute("Fade in", p => EditOps.SetFadeIn(C(p, id), v)));
        SecondsRow("Fade out (s)", () => Get(id)?.FadeOut ?? 0, v => _s.Execute("Fade out", p => EditOps.SetFadeOut(C(p, id), v)));
        foreach (bool fadeIn in new[] { true, false })
        {
            var row = Row(fadeIn ? "Fade-in curve" : "Fade-out curve");
            var curves = Enum.GetValues<FadeCurve>();
            var env = ClipTiming.GetEnvelope(track, clip);
            bool audio = track.Kind == TrackKind.Audio;
            FadeCurve now = fadeIn ? (audio ? ClipTiming.AudioInCurve(clip, env) : ClipTiming.VideoInCurve(clip, env))
                                   : (audio ? ClipTiming.AudioOutCurve(clip, env) : ClipTiming.VideoOutCurve(clip));
            var box = new ComboBox { ItemsSource = curves.Select(TimelineView.CurveLabel).ToList(), SelectedIndex = Array.IndexOf(curves, now) };
            bool isIn = fadeIn;
            box.SelectionChanged += (_, _) =>
            {
                if (box.SelectedIndex < 0) return;
                var picked = curves[box.SelectedIndex];
                if (picked == now) return;
                _s.Execute((isIn ? "Fade-in curve: " : "Fade-out curve: ") + picked, p => { if (isIn) C(p, id).FadeInCurve = picked; else C(p, id).FadeOutCurve = picked; });
            };
            row.Children.Add(Place(box, 1, 3));
        }
        _body.Children.Add(Note("Tip: drag the small triangles on a clip's top corners to fade. Overlap two clips on a track for a crossfade.", "TextFaint"));

        Section("Timing", null);
        var timing = new TextBlock { Style = (Style)FindResource("Dim"), FontFamily = (FontFamily)FindResource("MonoFont"), FontSize = 11.5 };
        void UpdateTiming()
        {
            var c = Get(id);
            if (c == null) return;
            timing.Text = $"Start      {Timecode.Format(c.Start, _s.Fps)}\nEnd        {Timecode.Format(c.End, _s.Fps)}\nDuration   {Timecode.Format(c.Duration, _s.Fps)}\nSource in  {Timecode.Format(c.SourceIn, _s.Fps)}";
        }
        UpdateTiming();
        _refreshers.Add(UpdateTiming);
        _body.Children.Add(timing);
    }

    /// <summary>Effects (BadFX): add, switch on/off, reorder, remove; each setting is a normal keyframeable row.</summary>
    private void BuildEffects(Guid id, Clip clip, string title = "Effects", string? emptyNote = null, bool audio = false)
    {
        Section(title, clip.Effects.Count == 0 ? null : () => _s.Execute("Remove all effects", p =>
        {
            var c = C(p, id);
            foreach (var e in c.Effects.ToList()) Effects.Remove(c, e.Id);
        }));
        var add = new Button { Content = "+ Add effect", Style = (Style)FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 6) };
        add.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = add };
            foreach (var t in Effects.All.Where(t => t.Audio == audio))
            {
                var mi = new MenuItem { Header = t.Name, ToolTip = t.Description };
                mi.Click += (_, _) =>
                {
                    string? file = null;
                    if (t.Id == Effects.Lut && (file = PickLut(null)) == null) return;          // a LUT needs its .cube file
                    _s.Execute($"Add {t.Name}", p => { var e = Effects.Add(C(p, id), t.Id); e.File = file; });
                };
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        };
        _body.Children.Add(add);
        for (int i = 0; i < clip.Effects.Count; i++)
        {
            var fx = clip.Effects[i];
            if (Effects.Find(fx.Type) is not { } type) continue;
            Guid fxId = fx.Id;
            var head = new DockPanel { Margin = new Thickness(0, 6, 0, 2) };
            Button Icon(string glyph, string tip, Action a, bool enabled = true)
            {
                var b = new Button { Content = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 11 }, ToolTip = tip, MinHeight = 20, Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(2, 0, 0, 0), IsEnabled = enabled };
                b.Click += (_, _) => a();
                DockPanel.SetDock(b, Dock.Right);
                head.Children.Add(b);
                return b;
            }
            Icon("\uE711", "Remove this effect", () => _s.Execute($"Remove {type.Name}", p => Effects.Remove(C(p, id), fxId)));
            Icon("\uE70D", "Later in the chain", () => _s.Execute("Move effect", p => Effects.Move(C(p, id), fxId, +1)), i < clip.Effects.Count - 1);
            Icon("\uE70E", "Earlier in the chain", () => _s.Execute("Move effect", p => Effects.Move(C(p, id), fxId, -1)), i > 0);
            var on = new CheckBox { Content = type.Name, IsChecked = fx.Enabled, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, ToolTip = type.Description };
            on.Click += (_, _) => _s.Execute(on.IsChecked == true ? $"{type.Name} on" : $"{type.Name} off", p =>
            {
                if (C(p, id).Effects.FirstOrDefault(e => e.Id == fxId) is { } e) e.Enabled = on.IsChecked == true;
            });
            head.Children.Add(on);
            _body.Children.Add(head);
            if (fx.Type == Effects.Lut)
            {
                var row = Row("File");
                string label = fx.File == null ? "Choose .cube…" : System.IO.Path.GetFileName(fx.File) + (System.IO.File.Exists(fx.File) ? "" : "  (missing!)");
                var pick = new Button { Content = label, Style = (Style)FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, ToolTip = fx.File };
                pick.Click += (_, _) =>
                {
                    if (PickLut(fx.File) is { } f) _s.Execute("LUT file", p => { if (C(p, id).Effects.FirstOrDefault(e => e.Id == fxId) is { } e) e.File = f; });
                };
                row.Children.Add(Place(pick, 1, 3));
                if (fx.File != null && System.IO.File.Exists(fx.File))
                {
                    try { var lut = CubeLut.Load(fx.File); _body.Children.Add(Note($"{lut.Title} · {lut.Size}³ entries", "TextFaint")); }
                    catch (Exception ex) { _body.Children.Add(Note("⚠ " + ex.Message, "Bad")); }
                }
            }
            foreach (var d in type.Params) ParamRow(id, d with { Id = fx.ParamId(d.Id) });
        }
        if (clip.Effects.Count == 0 || emptyNote != null)
            _body.Children.Add(Note(emptyNote ?? "Effects run on the picture before transform and colour, in this order, the same in preview and export.", "TextFaint"));
    }

    /// <summary>Asks for a .cube LUT file (null when cancelled or unreadable, with the reason shown).</summary>
    private string? PickLut(string? current)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a LUT (.cube)", Filter = "3D LUT (*.cube)|*.cube|All files|*.*",
            InitialDirectory = current != null ? System.IO.Path.GetDirectoryName(current) : null,
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return null;
        try { CubeLut.Load(dlg.FileName); return dlg.FileName; }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "LUT", MessageBoxButton.OK, MessageBoxImage.Warning); return null; }
    }

    /// <summary>The lane's rows for a clip: what moves together keyframes together (X and Y, the four crop edges…).</summary>
    private static List<KeyframeRow> KeyframeRowsFor(Clip clip, Track track, MediaAsset? media)
    {
        var rows = new List<KeyframeRow>();
        if (track.Kind == TrackKind.Video)
        {
            rows.Add(new("Position", [ParamIds.PositionX, ParamIds.PositionY]));
            rows.Add(new("Scale", [ParamIds.Scale]));
            rows.Add(new("Rotation", [ParamIds.Rotation]));
            rows.Add(new("Opacity", [ParamIds.Opacity]));
            if (clip.Kind != ClipKind.Title) rows.Add(new("Colour", ParamIds.Video.Where(d => d.Group == "Color Grading").Select(d => d.Id).ToList()));
            if (clip.Kind == ClipKind.Media && media?.HasVideo == true) rows.Add(new("Pan/Crop", ParamIds.Crop.Select(d => d.Id).ToList()));
            if (clip.Kind == ClipKind.Title) rows.Add(new("Typed", [ParamIds.TitleReveal]));
            foreach (var fx in clip.Effects)
                if (Effects.Find(fx.Type) is { } type) rows.Add(new(type.Name, type.Params.Where(p => p.Animatable).Select(p => fx.ParamId(p.Id)).ToList()));
            foreach (var mk in clip.Masks)
                rows.Add(new(mk.Name, Masks.Params.Select(p => mk.ParamId(p.Id)).ToList()));
        }
        else
        {
            rows.Add(new("Volume", [ParamIds.Volume]));
            rows.Add(new("Pan", [ParamIds.Pan]));
        }
        return rows;
    }

    private void BuildTitle(Guid id, Clip clip)
    {
        var t = clip.Title ?? new TitleSettings();
        TitleSettings T(Project p) => C(p, id).Title ??= new TitleSettings();
        TitleSettings? Now() => Get(id)?.Title;
        void Set(string label, Action<TitleSettings> change) => _s.Execute(label, p => change(T(p)));
        void Live(string label, double min, double max, Func<TitleSettings, double> get, Action<TitleSettings, double> set, int digits = 1) =>
            Slider1(label, min, max, () => Now() is { } x ? get(x) : min, v => set(T(_s.Project), Math.Round(v, digits)), "Title: " + label);
        void Colours(string label, (string Hex, string Name)[] palette, Func<TitleSettings, string?> get, Action<TitleSettings, string> set, bool alpha = false)
        {
            var row = Row(label);
            row.Children.Add(Place(ColorSwatches.Panel(palette, get(t), hex => Set("Title: " + label, x => set(x, hex)),
                () => ColorSwatches.Normalize(Dialogs.InputDialog.Ask(Window.GetWindow(this), label, alpha ? "Colour as hex (RRGGBB, or RRGGBBAA with transparency):" : "Colour as hex (RRGGBB):", get(t)?.TrimStart('#') ?? ""), alpha)), 1, 3));
        }

        Section("Text", null);
        var text = new TextBox { Text = t.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, VerticalContentAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 6) };
        text.LostFocus += (_, _) => { if (Now()?.Text != text.Text) _s.Execute("Title text", p => { T(p).Text = text.Text; C(p, id).Name = text.Text.Split('\n')[0]; }); };
        _body.Children.Add(text);
        var fontRow = Row("Font");
        var fonts = FontPicker.Create(t.FontFamily);
        fonts.SelectionChanged += (_, _) => { if (fonts.SelectedItem is FontPicker.Choice f && f.Name != Now()?.FontFamily) Set("Title font", x => x.FontFamily = f.Name); };
        fontRow.Children.Add(Place(fonts, 1, 3));
        Live("Size", 8, 400, x => x.FontSize, (x, v) => x.FontSize = v, 0);
        var style = Row("Style");
        var styleBar = new StackPanel { Orientation = Orientation.Horizontal };
        ToggleButton Toggle(string content, string tip, bool on, Action<bool> set, FontWeight? weight = null, FontStyle? italic = null)
        {
            var b = new ToggleButton { Content = new TextBlock { Text = content, FontWeight = weight ?? FontWeights.Normal, FontStyle = italic ?? FontStyles.Normal }, IsChecked = on, ToolTip = tip, MinWidth = 30, Height = 26, Margin = new Thickness(0, 0, 4, 0) };
            b.Click += (_, _) => set(b.IsChecked == true);
            styleBar.Children.Add(b);
            return b;
        }
        Toggle("B", "Bold", t.Bold, v => Set("Title bold", x => x.Bold = v), weight: FontWeights.Bold);
        Toggle("I", "Italic", t.Italic, v => Set("Title italic", x => x.Italic = v), italic: FontStyles.Italic);
        styleBar.Children.Add(new Border { Width = 10 });
        foreach (var (a, glyph, tip) in new[] { (TextAlign.Left, "\uE8E4", "Align left"), (TextAlign.Center, "\uE8E3", "Centre"), (TextAlign.Right, "\uE8E2", "Align right") })
        {
            var b = new ToggleButton { Content = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 12 }, IsChecked = t.Align == a, ToolTip = tip, MinWidth = 30, Height = 26, Margin = new Thickness(0, 0, 4, 0) };
            var align = a;
            b.Click += (_, _) => Set("Title alignment", x => x.Align = align);
            styleBar.Children.Add(b);
        }
        style.Children.Add(Place(styleBar, 1, 3));
        Live("Letter spacing", -20, 80, x => x.LetterSpacing, (x, v) => x.LetterSpacing = v);
        Live("Line spacing", 0.5, 3, x => x.LineSpacing, (x, v) => x.LineSpacing = v, 2);

        Section("Position", null);
        Live("Horizontal", 0, 1, x => x.HorizontalAnchor, (x, v) => x.HorizontalAnchor = v, 3);
        Live("Vertical", 0, 1, x => x.VerticalAnchor, (x, v) => x.VerticalAnchor = v, 3);
        _body.Children.Add(Note("0 = left / top edge, 1 = right / bottom edge. Transform › Position X/Y moves the whole title too (keyframeable).", "TextFaint"));

        Section("Fill & outline", null);
        Colours("Colour", ColorSwatches.TextColors, x => x.Color, (x, v) => x.Color = v);
        Check("Gradient", () => Now()?.Color2 != null, v => Set(v ? "Title gradient on" : "Title gradient off", x => x.Color2 = v ? (x.Color2 ?? "#FF5AA0") : null));
        if (t.Color2 != null) Colours("Gradient to", ColorSwatches.TextColors, x => x.Color2, (x, v) => x.Color2 = v);
        Live("Outline", 0, 20, x => x.OutlineWidth, (x, v) => x.OutlineWidth = v);
        if (t.OutlineWidth > 0) Colours("Outline colour", ColorSwatches.TextColors, x => x.OutlineColor, (x, v) => x.OutlineColor = v);

        Section("Shadow", null);
        Check("Drop shadow", () => Now()?.Shadow ?? true, v => Set(v ? "Title shadow on" : "Title shadow off", x => x.Shadow = v));
        if (t.Shadow)
        {
            Colours("Shadow colour", ColorSwatches.TextColors, x => x.ShadowColor, (x, v) => x.ShadowColor = v);
            Live("Strength", 0, 1, x => x.ShadowOpacity, (x, v) => x.ShadowOpacity = v, 2);
            Live("Distance", 0, 60, x => x.ShadowDistance, (x, v) => x.ShadowDistance = v);
            Live("Direction (°)", -180, 180, x => x.ShadowAngle, (x, v) => x.ShadowAngle = v, 0);
            Live("Softness", 0, 40, x => x.ShadowBlur, (x, v) => x.ShadowBlur = v);
        }

        Section("Glow", null);
        Check("Glow", () => Now()?.GlowColor != null, v => Set(v ? "Title glow on" : "Title glow off", x => x.GlowColor = v ? (x.GlowColor ?? "#FFD27A") : null));
        if (t.GlowColor != null)
        {
            Colours("Glow colour", ColorSwatches.TextColors, x => x.GlowColor, (x, v) => x.GlowColor = v);
            Live("Glow size", 1, 60, x => x.GlowSize, (x, v) => x.GlowSize = v);
        }

        Section("Box", null);
        Check("Box behind the text", () => Now()?.BackgroundColor != null, v => Set(v ? "Title box on" : "Title box off", x => x.BackgroundColor = v ? (x.BackgroundColor ?? "#000000B0") : null));
        if (t.BackgroundColor != null)
        {
            Colours("Box colour", ColorSwatches.BoxColors, x => x.BackgroundColor, (x, v) => x.BackgroundColor = v, alpha: true);
            Live("Padding", 0, 120, x => x.BoxPadding, (x, v) => x.BoxPadding = v, 0);
            Live("Rounded corners", 0, 80, x => x.BoxRadius, (x, v) => x.BoxRadius = v, 0);
        }

        Section("Animation", null);
        string[] inNames = ["None", "Fade in", "Slide up", "Slide in from left", "Pop", "Typewriter"];
        string[] outNames = ["None", "Fade out", "Slide down", "Slide out to right", "Pop out"];
        var inBox = new ComboBox { ItemsSource = inNames, SelectedIndex = 0 };
        var outBox = new ComboBox { ItemsSource = outNames, SelectedIndex = 0 };
        var inRow = Row("In"); inRow.Children.Add(Place(inBox, 1, 3));
        var inLen = new Slider { Minimum = 0.2, Maximum = 3, Value = 0.6, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Seconds" };
        var inLenRow = Row("In length (s)"); inLenRow.Children.Add(Place(inLen, 1, 3));
        var outRow = Row("Out"); outRow.Children.Add(Place(outBox, 1, 3));
        var outLen = new Slider { Minimum = 0.2, Maximum = 3, Value = 0.6, VerticalAlignment = VerticalAlignment.Center, ToolTip = "Seconds" };
        var outLenRow = Row("Out length (s)"); outLenRow.Children.Add(Place(outLen, 1, 3));
        var apply = new Button { Content = "Apply animation", Style = (Style)FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 0),
            ToolTip = "Writes keyframes and fades (editable on the keyframe lane); replaces this title's earlier animation." };
        apply.Click += (_, _) =>
        {
            var tin = (TitleIn)Math.Max(0, inBox.SelectedIndex);
            var tout = (TitleOut)Math.Max(0, outBox.SelectedIndex);
            double a = Math.Round(inLen.Value, 2), b = Math.Round(outLen.Value, 2);
            _s.Execute($"Title animation: {inNames[(int)tin]} / {outNames[(int)tout]}", p => TitleAnimations.Apply(C(p, id), p.Settings, tin, tout, a, b));
        };
        _body.Children.Add(apply);
        _body.Children.Add(Note("Animations are ordinary keyframes and fades: fine-tune them on the keyframe lane below.", "TextFaint"));

        var presets = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        void Preset(string name, Action<TitleSettings> apply)
        {
            var b = new Button { Content = name, Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 2, 8, 2) };
            b.Click += (_, _) => Set("Title preset: " + name, apply);
            presets.Children.Add(b);
        }
        // The gallery's title looks (Effects tab), applied on top of this title's current settings.
        foreach (var (name, _, look) in Presets.TitleLooks.Skip(1)) Preset(name, look);
        _body.Children.Add(presets);

        // My styles: looks the user saved, kept in the app settings (every project sees them).
        _body.Children.Add(new TextBlock { Text = "My styles", Foreground = Res("TextDim"), Margin = new Thickness(0, 6, 0, 4) });
        var mine = new WrapPanel();
        var styles = _s.Settings.TitleStyles;
        foreach (var saved in styles.ToList())
        {
            var b = new Button { Content = saved.Name, Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 2, 8, 2),
                ToolTip = "Apply this look (keeps the words). Right-click to rename or delete." };
            b.Click += (_, _) => Set("Title style: " + saved.Name, x => x.CopyLookFrom(saved.Look));
            var menu = new ContextMenu();
            var rename = new MenuItem { Header = "Rename…" };
            rename.Click += (_, _) =>
            {
                var name = Dialogs.InputDialog.Ask(Window.GetWindow(this), "Rename style", "Style name:", saved.Name)?.Trim();
                if (string.IsNullOrEmpty(name)) return;
                int i = styles.IndexOf(saved);
                if (i >= 0) styles[i] = saved with { Name = name };
                _s.Settings.Save(); Rebuild();
            };
            var update = new MenuItem { Header = "Update from this title" };
            update.Click += (_, _) =>
            {
                int i = styles.IndexOf(saved);
                if (i >= 0 && Now() is { } cur) styles[i] = saved with { Look = cur.WithText("") };
                _s.Settings.Save();
            };
            var delete = new MenuItem { Header = "Delete" };
            delete.Click += (_, _) => { styles.Remove(saved); _s.Settings.Save(); Rebuild(); };
            menu.Items.Add(rename); menu.Items.Add(update); menu.Items.Add(delete);
            b.ContextMenu = menu;
            mine.Children.Add(b);
        }
        var add = new Button { Content = "+ Save this style…", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 2, 8, 2),
            ToolTip = "Remember this title's look (font, colours, outline, shadow, glow, box, placement) to reuse on other titles." };
        add.Click += (_, _) =>
        {
            if (Now() is not { } cur) return;
            var name = Dialogs.InputDialog.Ask(Window.GetWindow(this), "Save title style", "Style name:", $"Style {styles.Count + 1}")?.Trim();
            if (string.IsNullOrEmpty(name)) return;
            styles.RemoveAll(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            styles.Add(new(name, cur.WithText("")));
            _s.Settings.Save(); Rebuild();
        };
        mine.Children.Add(add);
        _body.Children.Add(mine);
    }

    private void BuildTrack(Track track)
    {
        Guid id = track.Id;
        _body.Children.Add(new TextBlock { Text = $"Track — {track.Name}", Style = (Style)FindResource("SectionHeader"), FontSize = 14 });
        TextRow("Name", () => T(id)?.Name ?? "", v => _s.Execute("Rename track", p => p.ActiveSequence.FindTrack(id)!.Name = v));
        var colourRow = Row("Colour");
        colourRow.Children.Add(Place(ColorSwatches.Panel(track.Color, hex => _s.Execute("Track colour", p => p.ActiveSequence.FindTrack(id)!.Color = hex),
            () => ColorSwatches.Normalize(Dialogs.InputDialog.Ask(Window.GetWindow(this), "Track colour", "Colour as hex (e.g. E0884C):", track.Color ?? ""))), 1, 3));
        if (track.Kind == TrackKind.Audio)
        {
            Slider1("Volume (dB)", -60, 12, () => T(id)?.VolumeDb ?? 0, v => _s.Project.ActiveSequence.FindTrack(id)!.VolumeDb = Math.Round(v, 1), "Track volume");
            Slider1("Pan", -1, 1, () => T(id)?.Pan ?? 0, v => _s.Project.ActiveSequence.FindTrack(id)!.Pan = Math.Round(v, 2), "Track pan");
        }
        else
        {
            Slider1("Opacity (%)", 0, 100, () => T(id)?.Opacity ?? 100, v => _s.Project.ActiveSequence.FindTrack(id)!.Opacity = Math.Round(v, 1), "Track opacity");
        }
        Slider1("Height", 28, 240, () => T(id)?.Height ?? 56, v => _s.Project.ActiveSequence.FindTrack(id)!.Height = Math.Round(v), "Track height");
        if (track.Kind == TrackKind.Video)
            BuildEffects(id, track.FxHost ?? new Clip(), "Track effects",
                "Track effects run on every video clip on this track, after the clip's own effects (the same in preview and export). " +
                "On a picture-in-picture clip they follow the clip, not the whole frame. Tip: drag an effect from the gallery onto the track's empty space.");
        else
            BuildEffects(id, track.FxHost ?? new Clip(), "Track effects",
                "Track effects run on this track's mix (all its clips together, after their volume), the same live and in the export. " +
                "Tip: drag an audio preset from the gallery onto the track's empty space.", audio: true);
    }

    private void BuildProject()
    {
        var p = _s.Project;
        _body.Children.Add(new TextBlock { Text = "Project", Style = (Style)FindResource("SectionHeader"), FontSize = 14 });
        TextRow("Name", () => _s.Project.Name, v => _s.Execute("Rename project", pr => pr.Name = v));
        TextRow("Width", () => _s.Project.Settings.Width.ToString(), v => { if (int.TryParse(v, out var w) && w >= 16 && w <= 8192) _s.Execute("Project width", pr => pr.Settings.Width = w / 2 * 2); });
        TextRow("Height", () => _s.Project.Settings.Height.ToString(), v => { if (int.TryParse(v, out var h) && h >= 16 && h <= 8192) _s.Execute("Project height", pr => pr.Settings.Height = h / 2 * 2); });
        var fpsRow = Row("Frame rate");
        var fps = new ComboBox { ItemsSource = FrameRates.Common.Select(r => FrameRates.Describe(r)).ToList(), SelectedItem = FrameRates.Describe(p.Settings.FrameRate) };
        fps.SelectionChanged += (_, _) =>
        {
            int i = fps.SelectedIndex;
            if (i >= 0 && FrameRates.Common[i] != _s.Project.Settings.FrameRate) _s.Execute("Project frame rate", pr => pr.Settings.FrameRate = FrameRates.Common[i]);
        };
        fpsRow.Children.Add(Place(fps, 1, 3));
        var fitRow = Row("Clip framing");
        string[] fitLabels = ["Fit: whole picture, bars", "Fill: cover frame, crop", "Blur: whole picture, blurred backdrop"];
        var fitBox = new ComboBox { ItemsSource = fitLabels, SelectedIndex = (int)p.Settings.DefaultFit, ToolTip = "For clips whose shape differs from the project (e.g. vertical clips in 16:9). Each clip can override it in its Transform section." };
        fitBox.SelectionChanged += (_, _) =>
        {
            var f = (FrameFit)fitBox.SelectedIndex;
            if (fitBox.SelectedIndex >= 0 && _s.Project.Settings.DefaultFit != f) _s.Execute($"Default framing: {f}", pr => pr.Settings.DefaultFit = f);
        };
        fitRow.Children.Add(Place(fitBox, 1, 3));
        var presets = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (name, w, h) in new[] { ("1080p", 1920, 1080), ("4K", 3840, 2160), ("Vertical", 1080, 1920), ("Square", 1080, 1080), ("720p", 1280, 720) })
        {
            var b = new Button { Content = name, Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(8, 2, 8, 2) };
            b.Click += (_, _) => _s.Execute($"Project {name}", pr => { pr.Settings.Width = w; pr.Settings.Height = h; });
            presets.Children.Add(b);
        }
        _body.Children.Add(presets);
        var stats = new TextBlock { Style = (Style)FindResource("Dim"), Margin = new Thickness(0, 10, 0, 0) };
        void Update() => stats.Text = $"{_s.Project.Media.Count} media files · {_s.Sequence.AllClips.Count()} clips · {_s.Sequence.Tracks.Count} tracks\nDuration {Timecode.Format(_s.Sequence.Duration, _s.Fps)} · Audio {_s.Project.Settings.SampleRate / 1000.0:0.#} kHz stereo";
        Update();
        _refreshers.Add(Update);
        _body.Children.Add(stats);
        _body.Children.Add(Note("Select a clip to edit transform, speed, colour, audio and fades. Select a track header for track settings.", "TextFaint"));
    }

    // ------------------------------------------------------------------ row helpers
    // A track's id stands for its effects holder (TrackEffects), so the clip editors (effects, parameter rows) work on tracks too.
    private Clip? Get(Guid id) => _s.Sequence.FindClip(id) ?? _s.Sequence.FindTrack(id)?.FxHost;
    private static Clip C(Project p, Guid id) => p.ActiveSequence.FindClip(id)
        ?? (p.ActiveSequence.FindTrack(id) is { } t ? TrackEffects.Host(t) : throw new InvalidOperationException("Clip no longer exists."));
    private Track? T(Guid id) => _s.Sequence.FindTrack(id);
    private Brush Res(string key) => (Brush)FindResource(key);

    /// <summary>Masks: shapes that cut the picture or limit the clip's effects; edit them here or on the preview.</summary>
    private void BuildMasks(Guid id, Clip clip)
    {
        Section("Masks", clip.Masks.Count == 0 ? null : () => { _s.ActiveMask = null; _s.Execute("Remove masks", p => { var c = C(p, id); foreach (var m in c.Masks.ToList()) Masks.Remove(c, m.Id); }); });
        var targetRow = Row("Masks do");
        var target = new ComboBox { ItemsSource = new[] { "Cut the picture (show what's inside)", "Limit the effects to the masks" }, SelectedIndex = (int)clip.MaskTarget,
            ToolTip = "Cut the picture: outside the masks becomes see-through (round picture-in-picture, reveals).\nLimit the effects: the clip's effects only apply inside the masks (blur a face, a number plate)." };
        target.SelectionChanged += (_, _) => _s.Execute("Mask mode", p => C(p, id).MaskTarget = (MaskTarget)Math.Max(0, target.SelectedIndex));
        targetRow.Children.Add(Place(target, 1, 3));

        var add = new Button { Content = "+ Add mask", Style = (Style)FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 6) };
        add.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = add };
            foreach (var (label, kind) in new[] { ("Ellipse", MaskShapeKind.Ellipse), ("Rectangle", MaskShapeKind.Rectangle), ("Freehand (draw it on the preview)", MaskShapeKind.Polygon) })
            {
                var mi = new MenuItem { Header = label };
                mi.Click += (_, _) =>
                {
                    Guid made = Guid.Empty;
                    _s.Execute($"Add {kind} mask", p => made = Masks.Add(C(p, id), kind, kind == MaskShapeKind.Polygon ? "Freehand" : null).Id);
                    _s.ActiveMask = made;
                    _s.DrawingMask = kind == MaskShapeKind.Polygon;
                    Rebuild();
                };
                menu.Items.Add(mi);
            }
            menu.IsOpen = true;
        };
        _body.Children.Add(add);

        for (int i = 0; i < clip.Masks.Count; i++)
        {
            var mask = clip.Masks[i];
            Guid mid = mask.Id;
            MaskShape? M(Project p) => C(p, id).Masks.FirstOrDefault(m => m.Id == mid);
            var head = new DockPanel { Margin = new Thickness(0, 8, 0, 2) };
            Button Icon(string glyph, string tip, Action a)
            {
                var b = new Button { Content = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 11 }, ToolTip = tip, MinHeight = 20, Padding = new Thickness(4, 1, 4, 1), Margin = new Thickness(2, 0, 0, 0) };
                b.Click += (_, _) => a();
                DockPanel.SetDock(b, Dock.Right);
                head.Children.Add(b);
                return b;
            }
            Icon("\uE711", "Remove this mask", () => { if (_s.ActiveMask == mid) _s.ActiveMask = null; _s.Execute("Remove mask", p => Masks.Remove(C(p, id), mid)); });
            bool editing = _s.ActiveMask == mid;
            var edit = new System.Windows.Controls.Primitives.ToggleButton { Content = editing ? "Editing on preview" : "Edit on preview", IsChecked = editing, Margin = new Thickness(4, 0, 0, 0), Padding = new Thickness(6, 1, 6, 1),
                ToolTip = "Show this mask's handles on the preview: drag inside to move, corners to size, the knob to rotate" + (mask.Kind == MaskShapeKind.Polygon ? ", the dots to reshape. 'Redraw' draws a new freehand shape." : ".") };
            edit.Click += (_, _) => { _s.DrawingMask = false; _s.ActiveMask = edit.IsChecked == true ? mid : null; Rebuild(); };
            DockPanel.SetDock(edit, Dock.Right);
            head.Children.Add(edit);
            if (mask.Kind == MaskShapeKind.Polygon)
            {
                var redraw = new Button { Content = "Redraw", Style = (Style)FindResource("SecondaryButton"), Padding = new Thickness(6, 1, 6, 1), Margin = new Thickness(4, 0, 0, 0), ToolTip = "Draw this shape again on the preview (press, draw, release)" };
                redraw.Click += (_, _) => { _s.ActiveMask = mid; _s.DrawingMask = true; Rebuild(); };
                DockPanel.SetDock(redraw, Dock.Right);
                head.Children.Add(redraw);
            }
            var on = new CheckBox { Content = mask.Name, IsChecked = mask.Enabled, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            on.Click += (_, _) => _s.Execute(on.IsChecked == true ? "Mask on" : "Mask off", p => { if (M(p) is { } m) m.Enabled = on.IsChecked == true; });
            head.Children.Add(on);
            _body.Children.Add(head);
            if (editing && _s.DrawingMask)
                _body.Children.Add(Note("Draw the shape on the preview: press, draw around what you want, release.", "Accent"));

            var opts = new WrapPanel { Margin = new Thickness(0, 0, 0, 2) };
            var invert = new CheckBox { Content = "Invert", IsChecked = mask.Invert, Margin = new Thickness(0, 0, 12, 0), ToolTip = "Use everything outside the shape instead" };
            invert.Click += (_, _) => _s.Execute("Invert mask", p => { if (M(p) is { } m) m.Invert = invert.IsChecked == true; });
            opts.Children.Add(invert);
            if (i > 0)
            {
                var combine = new ComboBox { ItemsSource = new[] { "Add to the masks above", "Cut out of the masks above", "Keep only the overlap" }, SelectedIndex = (int)mask.Combine, MinWidth = 170 };
                combine.SelectionChanged += (_, _) => _s.Execute("Mask combine", p => { if (M(p) is { } m) m.Combine = (MaskCombine)Math.Max(0, combine.SelectedIndex); });
                opts.Children.Add(combine);
            }
            _body.Children.Add(opts);
            foreach (var d in Masks.Params) ParamRow(id, d with { Id = mask.ParamId(d.Id) });
        }
        if (clip.Masks.Count == 0)
            _body.Children.Add(Note("Add a shape to show only part of the picture, or to keep the clip's effects inside it (blur a face). Positions and sizes are fractions of the picture: 0.5 is the middle.", "TextFaint"));
    }

    /// <summary>Lift / gamma / gain wheels: one undo step per drag; one value per clip (no keyframes).</summary>
    private void BuildWheels(Guid id)
    {
        Section("Colour wheels", () => _s.Execute("Reset colour wheels", p => { foreach (var pid in ColorWheels.AllParamIds) C(p, id).Params.Remove(pid); }));
        var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        foreach (var wheel in ColorWheels.All)
        {
            var w = wheel;
            string label = w switch { ColorWheels.Wheel.Lift => "Shadows", ColorWheels.Wheel.Gamma => "Midtones", _ => "Highlights" };
            var control = new ColorWheelControl(label) { ToolTip = $"{label} ({w.ToString().ToLowerInvariant()})" };
            double V(string pid) => Get(id) is { } c && c.Params.TryGetValue(pid, out var v) ? v.Value : 0;
            bool began = false;
            control.EditStarted += () => { if (!_s.History.InTransaction) { _s.History.Begin($"Colour wheel: {label}"); _editing = true; began = true; } };
            control.EditEnded += () => { if (began) { began = false; _editing = false; _s.History.Commit(); Refresh(); } };
            control.ValueChanged += (x, y, m) =>
            {
                if (Get(id) is not { } c) return;
                void Put(string pid, double v) { if (Math.Abs(v) < 1e-9) c.Params.Remove(pid); else c.GetOrCreateParam(pid).Value = v; }
                if (began)
                {
                    Put(ColorWheels.X(w), x); Put(ColorWheels.Y(w), y); Put(ColorWheels.Master(w), m);
                    _s.History.NotifyLiveChange();
                }
                else _s.Execute($"Colour wheel: {label}", p => { var cc = C(p, id); void P(string pid, double v) { if (Math.Abs(v) < 1e-9) cc.Params.Remove(pid); else cc.GetOrCreateParam(pid).Value = v; } P(ColorWheels.X(w), x); P(ColorWheels.Y(w), y); P(ColorWheels.Master(w), m); });
            };
            void Update() => control.Show(V(ColorWheels.X(w)), V(ColorWheels.Y(w)), V(ColorWheels.Master(w)));
            Update();
            _refreshers.Add(Update);
            row.Children.Add(control);
        }
        _body.Children.Add(row);
        _body.Children.Add(Note("Pull a wheel towards a colour to tint the shadows, midtones or highlights; the sliders set their brightness. One setting for the whole clip.", "TextFaint"));
    }

    private void Section(string title, Action? reset)
    {
        var collapsed = _s.Settings.CollapsedInspectorSections;
        bool isCollapsed = collapsed.Contains(title);
        var g = new Grid { Margin = new Thickness(0, 12, 0, 2), Background = Brushes.Transparent, Cursor = Cursors.Hand, ToolTip = "Click to fold or unfold" };
        var label = new TextBlock { Text = (isCollapsed ? "▸  " : "▾  ") + title, Style = (Style)FindResource("SectionHeader"), Margin = new Thickness(0) };
        g.Children.Add(label);
        if (reset != null)
        {
            var b = new Button { Content = new TextBlock { Text = "\uE7A7", Style = (Style)FindResource("Icon"), FontSize = 12 }, HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Reset section", MinHeight = 20, Padding = new Thickness(4, 1, 4, 1) };
            b.Click += (_, _) => reset();
            g.Children.Add(b);
        }
        _root.Children.Add(g);
        _root.Children.Add(new Border { Height = 1, Background = Res("BorderBrush"), Margin = new Thickness(0, 2, 0, 4) });
        var body = new StackPanel { Visibility = isCollapsed ? Visibility.Collapsed : Visibility.Visible };
        _root.Children.Add(body);
        _body = body;
        // Preview stage: the Inspector is a ScrollViewer, which takes plain mouse-downs for itself (focus).
        g.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && FindAncestor<Button>(d) is { } b && b != null && g.Children.Contains(b)) return;   // the reset button
            e.Handled = true;
            bool fold = body.Visibility == Visibility.Visible;
            body.Visibility = fold ? Visibility.Collapsed : Visibility.Visible;
            label.Text = (fold ? "▸  " : "▾  ") + title;
            if (fold) { if (!collapsed.Contains(title)) collapsed.Add(title); } else collapsed.Remove(title);
        };
    }

    private TextBlock Note(string text, string brush) =>
        new() { Text = text, Style = (Style)FindResource("Dim"), Foreground = Res(brush), FontSize = 11, Margin = new Thickness(0, 4, 0, 4) };

    private Grid Row(string label)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 2), MinHeight = 26 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        g.Children.Add(new TextBlock { Text = label, Foreground = Res("TextDim"), VerticalAlignment = VerticalAlignment.Center, FontSize = 12 });
        _body.Children.Add(g);
        return g;
    }

    private static UIElement Place(UIElement e, int col, int span = 1)
    {
        Grid.SetColumn(e, col);
        Grid.SetColumnSpan(e, span);
        return e;
    }

    private TextBox NumberBox(string text, Action<double> commit)
    {
        var tb = new TextBox { Text = text, HorizontalContentAlignment = HorizontalAlignment.Right, Margin = new Thickness(6, 0, 0, 0) };
        void Apply()
        {
            if (double.TryParse(tb.Text.Replace(',', '.').TrimEnd('%', '×', 'x', '°'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) commit(v);
        }
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); Keyboard.ClearFocus(); } };
        tb.LostKeyboardFocus += (_, _) => Apply();
        return tb;
    }

    /// <summary>A keyframeable parameter: slider + number box + keyframe diamond.</summary>
    private void ParamRow(Guid id, ParamDescriptor d)
    {
        var row = Row(d.Label);
        var slider = new Slider { Minimum = d.Min, Maximum = d.Max, VerticalAlignment = VerticalAlignment.Center, SmallChange = d.Step, LargeChange = (d.Max - d.Min) / 20 };
        // Position sliders: show a useful range around zero rather than ±4000 px.
        if (d.Id is ParamIds.PositionX) { slider.Minimum = -_s.Project.Settings.Width; slider.Maximum = _s.Project.Settings.Width; }
        if (d.Id is ParamIds.PositionY) { slider.Minimum = -_s.Project.Settings.Height; slider.Maximum = _s.Project.Settings.Height; }
        bool updating = false;
        double Current() => Get(id) is { } c ? c.Param(d.Id, Math.Clamp(_s.Playhead, c.Start, c.End)) : d.Default;
        var box = NumberBox("", v => _s.Execute(d.Label, p => SetParam(p, id, d.Id, Math.Clamp(v, d.Min, d.Max))));
        var key = new ToggleButton { Content = new TextBlock { Text = "◆", FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }, ToolTip = "Toggle keyframe at playhead", MinHeight = 20, Padding = new Thickness(3, 1, 3, 1), Margin = new Thickness(4, 0, 0, 0) };
        if (!d.Animatable) { key.Visibility = Visibility.Hidden; key.ToolTip = null; row.ToolTip = "This setting can't change during the clip (it uses one value for the whole clip)."; }
        slider.PreviewMouseLeftButtonDown += (_, _) => { if (!_s.History.InTransaction) { _editing = true; _s.History.Begin(d.Label); } };
        slider.PreviewMouseLeftButtonUp += (_, _) => { if (_editing) { _editing = false; _s.History.Commit(); Refresh(); } };
        slider.LostMouseCapture += (_, _) => { if (_editing && Mouse.LeftButton != MouseButtonState.Pressed) { _editing = false; _s.History.Commit(); Refresh(); } };
        slider.ValueChanged += (_, e) =>
        {
            if (updating) return;
            double v = Math.Round(e.NewValue / d.Step) * d.Step;
            if (_editing) { SetParam(_s.Project, id, d.Id, v); _s.History.NotifyLiveChange(); box.Text = Format(v, d); }
            else _s.Execute(d.Label, p => SetParam(p, id, d.Id, v));
        };
        key.Click += (_, _) => _s.Execute("Keyframe " + d.Label, p =>
        {
            var c = C(p, id);
            var av = c.GetOrCreateParam(d.Id);
            long local = Math.Clamp(FrameRates.SnapToFrame(_s.Playhead, p.Settings.FrameRate), c.Start, c.End) - c.Start;
            var existing = av.Keyframes.FirstOrDefault(k => k.Time == local);
            if (existing != null)
            {
                av.Keyframes.Remove(existing);
                if (av.Keyframes.Count == 0) av.Value = existing.Value;
            }
            else
            {
                av.SetKeyframe(local, av.Evaluate(local), Interpolation.Smooth);
            }
        });
        var interp = new ContextMenu();
        foreach (var mode in Enum.GetValues<Interpolation>())
        {
            var mi = new MenuItem { Header = $"Interpolation: {mode}" };
            mi.Click += (_, _) => _s.Execute("Keyframe interpolation", p =>
            {
                var c = C(p, id);
                if (!c.Params.TryGetValue(d.Id, out var av)) return;
                long local = _s.Playhead - c.Start;
                // Applies to the segment the playhead is in (or the key at the playhead).
                var k = av.Keyframes.LastOrDefault(k => k.Time <= local) ?? av.Keyframes.FirstOrDefault();
                if (k != null) k.Interp = mode;
            });
            interp.Items.Add(mi);
        }
        var clear = new MenuItem { Header = "Remove all keyframes" };
        clear.Click += (_, _) => _s.Execute("Clear keyframes", p => { var c = C(p, id); if (c.Params.TryGetValue(d.Id, out var av)) { av.Value = av.Evaluate(_s.Playhead - c.Start); av.Keyframes.Clear(); } });
        interp.Items.Add(new Separator());
        interp.Items.Add(clear);
        key.ContextMenu = interp;

        row.Children.Add(Place(slider, 1));
        row.Children.Add(Place(box, 2));
        row.Children.Add(Place(key, 3));
        void Update()
        {
            updating = true;
            double v = Current();
            slider.Value = Math.Clamp(v, slider.Minimum, slider.Maximum);
            if (!box.IsKeyboardFocused) box.Text = Format(v, d);
            var c = Get(id);
            var av = c != null && c.Params.TryGetValue(d.Id, out var a) ? a : null;
            long local = c == null ? 0 : FrameRates.SnapToFrame(_s.Playhead, _s.Fps) - c.Start;
            key.IsChecked = av?.Keyframes.Any(k => k.Time == local) == true;
            key.Opacity = av?.IsAnimated == true ? 1 : 0.45;
            updating = false;
        }
        Update();
        _refreshers.Add(Update);
    }

    private void SetParam(Project p, Guid id, string paramId, double v) => ParamEdit.Set(p, C(p, id), paramId, v, _s.Playhead);

    private static string Format(double v, ParamDescriptor d) =>
        (d.Step >= 1 ? v.ToString("0", CultureInfo.InvariantCulture) : d.Step >= 0.1 ? v.ToString("0.0", CultureInfo.InvariantCulture) : v.ToString("0.00", CultureInfo.InvariantCulture)) + (d.Unit is "%" or "°" ? d.Unit : "");

    /// <summary>Non-keyframed slider for plain properties (title size, track volume…).</summary>
    private void Slider1(string label, double min, double max, Func<double> get, Action<double> setLive, string undoLabel)
    {
        var row = Row(label);
        var slider = new Slider { Minimum = min, Maximum = max, VerticalAlignment = VerticalAlignment.Center };
        var box = NumberBox("", v => _s.Execute(undoLabel, _ => setLive(Math.Clamp(v, min, max))));
        bool updating = false;
        slider.PreviewMouseLeftButtonDown += (_, _) => { if (!_s.History.InTransaction) { _editing = true; _s.History.Begin(undoLabel); } };
        slider.PreviewMouseLeftButtonUp += (_, _) => { if (_editing) { _editing = false; _s.History.Commit(); Refresh(); } };
        slider.ValueChanged += (_, e) =>
        {
            if (updating) return;
            if (_editing) { setLive(e.NewValue); _s.History.NotifyLiveChange(); box.Text = get().ToString("0.##", CultureInfo.InvariantCulture); }
            else _s.Execute(undoLabel, _ => setLive(e.NewValue));
        };
        row.Children.Add(Place(slider, 1));
        row.Children.Add(Place(box, 2));
        void Update()
        {
            updating = true;
            slider.Value = Math.Clamp(get(), min, max);
            if (!box.IsKeyboardFocused) box.Text = get().ToString("0.##", CultureInfo.InvariantCulture);
            updating = false;
        }
        Update();
        _refreshers.Add(Update);
    }

    private void SecondsRow(string label, Func<long> get, Action<long> set)
    {
        var row = Row(label);
        var box = NumberBox("", v => set(Flicks.FromSeconds(Math.Max(0, v))));
        row.Children.Add(Place(box, 2));
        void Update() { if (!box.IsKeyboardFocused) box.Text = Flicks.ToSeconds(get()).ToString("0.00", CultureInfo.InvariantCulture); }
        Update();
        _refreshers.Add(Update);
    }

    private void TextRow(string label, Func<string> get, Action<string> set)
    {
        var row = Row(label);
        var tb = new TextBox();
        tb.KeyDown += (_, e) => { if (e.Key == Key.Enter) Keyboard.ClearFocus(); };
        tb.LostKeyboardFocus += (_, _) => { if (tb.Text != get()) set(tb.Text.Trim()); };
        row.Children.Add(Place(tb, 1, 3));
        void Update() { if (!tb.IsKeyboardFocused) tb.Text = get(); }
        Update();
        _refreshers.Add(Update);
    }

    private void Check(string label, Func<bool> get, Action<bool> set)
    {
        var cb = new CheckBox { Content = label, Margin = new Thickness(110, 4, 0, 4) };
        bool updating = false;
        cb.Checked += (_, _) => { if (!updating) set(true); };
        cb.Unchecked += (_, _) => { if (!updating) set(false); };
        _body.Children.Add(cb);
        void Update() { updating = true; cb.IsChecked = get(); updating = false; }
        Update();
        _refreshers.Add(Update);
    }
}
