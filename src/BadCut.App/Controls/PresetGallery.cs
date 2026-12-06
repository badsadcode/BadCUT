using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadCut.App.Services;
using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Export;
using BadCut.Timeline;

namespace BadCut.App.Controls;

/// <summary>
/// The Effects tab: a Vegas-style gallery. Categories (title looks, solid colours, each effect, colour looks) on the
/// left with search and favourites; thumbnails of every preset on the right. Title tiles are drawn by the real title
/// renderer; effect and look tiles are the selected clip's frame rendered through the EXPORT path with the preset
/// applied, so a tile shows what you'll get. Click a tile to use it (generators insert at the playhead, effects and
/// looks go on the selected clips) or drag it onto the timeline.
/// </summary>
public sealed class PresetGallery : Grid
{
    public const string DataFormat = "BadCut.Preset";
    private const string FavouritesFilter = "★";
    private const string MyStylesGroup = "My title styles";

    private readonly EditorSession _s;
    private readonly Action<Preset> _use;
    private readonly TextBox _search = new() { Margin = new Thickness(0, 0, 0, 6), ToolTip = "Search effects, titles, looks…" };
    private readonly WrapPanel _filters = new() { Margin = new Thickness(0, 0, 0, 6) };
    private readonly ListBox _groups = new() { BorderThickness = new Thickness(0), Background = Brushes.Transparent };
    private readonly WrapPanel _tiles = new() { Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _info = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(8, 6, 4, 2), MinHeight = 32 };
    private string _filter = "All";
    private static readonly string[] SectionOrder = [Presets.Generators, Presets.EffectsSection, Presets.Looks, Presets.AudioSection];
    private string? _group = "Titles & Text";

    // Rendered tiles: title looks by JSON, effect/look frames by sample + preset.
    private readonly Dictionary<string, ImageSource?> _thumbs = [];
    private CancellationTokenSource? _renderCts;
    private string _sampleKey = "";

    public PresetGallery(EditorSession s, Action<Preset> use)
    {
        _s = s;
        _use = use;
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var left = new DockPanel { Margin = new Thickness(10, 8, 4, 8) };
        DockPanel.SetDock(_search, Dock.Top);
        DockPanel.SetDock(_filters, Dock.Top);
        left.Children.Add(_search);
        left.Children.Add(_filters);
        left.Children.Add(_groups);
        Children.Add(left);

        var right = new DockPanel { Margin = new Thickness(0, 8, 8, 8) };
        var infoBorder = new Border { Child = _info, BorderThickness = new Thickness(0, 1, 0, 0) };
        infoBorder.SetResourceReference(Border.BorderBrushProperty, "Bg3");
        _info.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        DockPanel.SetDock(infoBorder, Dock.Bottom);
        right.Children.Add(infoBorder);
        right.Children.Add(new ScrollViewer { Content = _tiles, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        SetColumn(right, 1);
        Children.Add(right);

        foreach (var f in new[] { "All", Presets.Generators, Presets.EffectsSection, Presets.Looks, Presets.AudioSection, FavouritesFilter })
        {
            var b = new Button { Content = f == FavouritesFilter ? "★ Favourites" : f, Tag = f, Margin = new Thickness(0, 0, 4, 4), Padding = new Thickness(6, 1, 6, 1), FontSize = 11.5 };
            b.SetResourceReference(StyleProperty, "SecondaryButton");
            b.Click += (_, _) => { _filter = f; _search.Text = ""; RebuildGroups(); };
            _filters.Children.Add(b);
        }
        _search.TextChanged += (_, _) => RebuildTiles();
        _groups.SelectionChanged += (_, _) =>
        {
            if (_groups.SelectedItem is ListBoxItem { Tag: string g }) { _group = g; if (_search.Text.Length > 0) _search.Text = ""; else RebuildTiles(); }
        };
        s.SelectionChanged += () => { if (IsVisible) RefreshSample(); };
        IsVisibleChanged += (_, _) => { if (IsVisible) { RebuildGroups(); RefreshSample(); } };
        RebuildGroups();
    }

    /// <summary>Built-in presets plus the user's saved title styles.</summary>
    private List<Preset> AllPresets()
    {
        var list = Presets.All.ToList();
        foreach (var st in _s.Settings.TitleStyles)
        {
            var look = st.Look.WithText(st.Name);
            list.Add(new Preset($"mystyle/{Presets.Slug(st.Name)}", Presets.Generators, MyStylesGroup, st.Name, PresetKind.Generator, "Your saved title style.")
            {
                Title = look,
                Create = () => new Clip { Kind = ClipKind.Title, Name = st.Name, Duration = Core.Time.Flicks.PerSecond * 4, FadeIn = Core.Time.Flicks.PerSecond / 2,
                    FadeOut = Core.Time.Flicks.PerSecond / 2, Title = st.Look.WithText("Your Title") },
            });
        }
        return list;
    }

    private bool IsFavourite(string group) => _s.Settings.FavoritePresetGroups.Contains(group);

    private void RebuildGroups()
    {
        foreach (Button b in _filters.Children)
            b.Opacity = (string)b.Tag == _filter ? 1 : 0.6;
        var groups = AllPresets()
            .Where(p => _filter == "All" || p.Section == _filter || (_filter == FavouritesFilter && IsFavourite(p.Group)))
            .Select(p => (p.Section, p.Group)).Distinct()
            .OrderBy(g => Array.IndexOf(SectionOrder, g.Section)).ToList();             // stable: keeps each section's own order
        _groups.Items.Clear();
        string? lastSection = null;
        ListBoxItem? select = null;
        foreach (var (section, group) in groups)
        {
            if (section != lastSection && _filter is "All" or FavouritesFilter)
            {
                var header = new ListBoxItem { Content = section.ToUpperInvariant(), IsEnabled = false, FontSize = 10.5, Margin = new Thickness(0, lastSection == null ? 0 : 8, 0, 2) };
                header.SetResourceReference(Control.ForegroundProperty, "TextFaint");
                _groups.Items.Add(header);
            }
            lastSection = section;
            var star = new TextBlock { Text = IsFavourite(group) ? "★" : "☆", Width = 16, Cursor = Cursors.Hand, ToolTip = "Favourite" };
            star.SetResourceReference(TextBlock.ForegroundProperty, IsFavourite(group) ? "Accent" : "TextFaint");
            string g = group;
            star.MouseLeftButtonDown += (_, e) =>
            {
                var favs = _s.Settings.FavoritePresetGroups;
                if (!favs.Remove(g)) favs.Add(g);
                _s.Settings.Save();
                e.Handled = true;
                RebuildGroups();
            };
            var row = new DockPanel();
            DockPanel.SetDock(star, Dock.Left);
            row.Children.Add(star);
            row.Children.Add(new TextBlock { Text = group, TextTrimming = TextTrimming.CharacterEllipsis });
            var item = new ListBoxItem { Content = row, Tag = group, Padding = new Thickness(4, 3, 4, 3) };
            _groups.Items.Add(item);
            if (group == _group) select = item;
        }
        if (groups.Count == 0)
            _groups.Items.Add(new ListBoxItem { Content = new TextBlock { Text = "No favourites yet: click ☆ next to a category.", TextWrapping = TextWrapping.Wrap }, IsEnabled = false });
        select ??= _groups.Items.OfType<ListBoxItem>().FirstOrDefault(i => i.Tag is string);
        if (select != null) { _group = (string)select.Tag; _groups.SelectedItem = select; }
        RebuildTiles();
    }

    private void RebuildTiles()
    {
        _tiles.Children.Clear();
        string q = _search.Text.Trim();
        var shown = q.Length > 0
            ? AllPresets().Where(p => $"{p.Group} {p.Name} {p.Description} {p.Section}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList()
            : AllPresets().Where(p => p.Group == _group).ToList();
        foreach (var p in shown) _tiles.Children.Add(Tile(p, q.Length > 0));
        if (shown.Count == 0) _tiles.Children.Add(new TextBlock { Text = "Nothing matches.", Margin = new Thickness(6) });
        var first = shown.FirstOrDefault();
        _info.Text = first == null ? "" : GroupHelp(first);
        RenderPending();
    }

    private static string GroupHelp(Preset p) => p.Kind == PresetKind.Generator
        ? "Click a tile to insert it at the playhead, or drag it onto a track."
        : "Click a tile to apply it to the selected clip(s), or drag it onto a clip. Fine-tune it in the Inspector afterwards.";

    private FrameworkElement Tile(Preset p, bool showGroup)
    {
        const double w = 128, h = 72;
        var picture = new Grid { Width = w, Height = h, ClipToBounds = true };
        picture.Children.Add(new Border { Background = Checker });
        var image = new Image { Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        picture.Children.Add(image);
        if (p.Color != null)
            picture.Children.Add(new Border { Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p.Color)) });
        else if (p.Title != null)
            image.Source = TitleThumb(p.Title);
        else if (p.IsAudio)
            picture.Children.Add(AudioTile(p));
        else
        {
            image.Tag = p;                                          // filled in by RenderPending
            if (_thumbs.TryGetValue(ThumbKey(p), out var src)) image.Source = src;
        }

        var label = new TextBlock { Text = showGroup ? $"{p.Group}: {p.Name}" : p.Name, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 3, 2, 0), HorizontalAlignment = HorizontalAlignment.Center };
        var stack = new StackPanel();
        stack.Children.Add(new Border { Child = picture, CornerRadius = new CornerRadius(4), ClipToBounds = true });
        stack.Children.Add(label);
        var tile = new Border { Child = stack, Width = w + 8, Padding = new Thickness(3), Margin = new Thickness(0, 0, 6, 8), CornerRadius = new CornerRadius(6), Cursor = Cursors.Hand, Background = Brushes.Transparent,
            ToolTip = $"{p.Group}: {p.Name}\n{p.Description}\n\n{GroupHelp(p)}" };
        tile.MouseEnter += (_, _) => { tile.SetResourceReference(Border.BackgroundProperty, "Bg3"); _info.Text = $"{p.Group}: {p.Name}. {p.Description}"; };
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;

        Point? down = null;
        tile.MouseLeftButtonDown += (_, e) => { down = e.GetPosition(tile); tile.CaptureMouse(); e.Handled = true; };
        tile.MouseMove += (_, e) =>
        {
            if (down is not Point d || e.LeftButton != MouseButtonState.Pressed) return;
            var now = e.GetPosition(tile);
            if (Math.Abs(now.X - d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(now.Y - d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            down = null;
            tile.ReleaseMouseCapture();
            DragDrop.DoDragDrop(tile, new DataObject(DataFormat, p.Id), DragDropEffects.Copy);
        };
        tile.MouseLeftButtonUp += (_, e) =>
        {
            bool click = down != null;
            down = null;
            tile.ReleaseMouseCapture();
            if (click && tile.IsMouseOver) _use(p);
        };
        return tile;
    }

    /// <summary>Audio presets have no picture: a waveform-ish glyph on the group's colour.</summary>
    private static FrameworkElement AudioTile(Preset p)
    {
        var (a, b) = p.Group switch
        {
            "Voice" => (Color.FromRgb(0x6B, 0x3F, 0xD4), Color.FromRgb(0xFF, 0x5A, 0xA0)),
            "Dynamics" => (Color.FromRgb(0x15, 0x9A, 0x9C), Color.FromRgb(0x4C, 0xD9, 0x7B)),
            _ => (Color.FromRgb(0x24, 0x24, 0x2C), Color.FromRgb(0xF0, 0x8A, 0x24)),
        };
        var glyph = new TextBlock
        {
            Text = p.Group switch { "Voice" => "\uE720", "Dynamics" => "\uE767", _ => "\uE74F" },        // microphone, speaker, muted speaker
            FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 30, Foreground = Brushes.White, Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        return new Border { Background = new LinearGradientBrush(a, b, 35), Child = glyph };
    }

    /// <summary>Finds a preset by id (built-in or a saved style), for drops on the timeline.</summary>
    public Preset? Find(string id) => AllPresets().FirstOrDefault(p => p.Id == id);

    // ------------------------------------------------------------------ thumbnails

    private static readonly Brush Checker = MakeChecker();

    private static Brush MakeChecker()
    {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x42)), null, new RectangleGeometry(new Rect(0, 0, 16, 16))));
        g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x33)), null, new GeometryGroup { Children = { new RectangleGeometry(new Rect(0, 0, 8, 8)), new RectangleGeometry(new Rect(8, 8, 8, 8)) } }));
        var b = new DrawingBrush(g) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 16, 16), ViewportUnits = BrushMappingMode.Absolute };
        b.Freeze();
        return b;
    }

    private ImageSource? TitleThumb(TitleSettings look)
    {
        if (TitleRasterizer.Current is not { } rasterizer) return null;
        string key = "title|" + System.Text.Json.JsonSerializer.Serialize(look);
        if (_thumbs.TryGetValue(key, out var have)) return have;
        try
        {
            const int w = 768, h = 432;
            var img = rasterizer.Render(look, w, h);
            var px = new byte[img.Bgra.Length];                  // straight → premultiplied for WPF
            for (int i = 0; i < px.Length; i += 4)
            {
                int a = img.Bgra[i + 3];
                px[i] = (byte)(img.Bgra[i] * a / 255); px[i + 1] = (byte)(img.Bgra[i + 1] * a / 255); px[i + 2] = (byte)(img.Bgra[i + 2] * a / 255); px[i + 3] = (byte)a;
            }
            BitmapSource bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Pbgra32, null, px, w * 4);
            // Zoom in on the text (with room for box, shadow and glow), keeping the tile's 16:9, like Vegas's tiles.
            if (img.W > 0 && img.H > 0)
            {
                double pad = Math.Max(img.H * 0.45, 14);
                double cw = img.W + 2 * pad, ch = img.H + 2 * pad;
                if (cw / ch < 16.0 / 9) cw = ch * 16 / 9; else ch = cw * 9 / 16;
                cw = Math.Min(cw, w); ch = Math.Min(ch, h);
                double cx = Math.Clamp(img.X + img.W / 2 - cw / 2, 0, w - cw), cy = Math.Clamp(img.Y + img.H / 2 - ch / 2, 0, h - ch);
                bmp = new CroppedBitmap(bmp, new Int32Rect((int)cx, (int)cy, Math.Max(1, (int)cw), Math.Max(1, (int)ch)));
            }
            bmp.Freeze();
            return _thumbs[key] = bmp;
        }
        catch { return _thumbs[key] = null; }
    }

    /// <summary>The clip whose frame the effect tiles show: the selected video clip, else the one under the playhead, else the first.</summary>
    private (Clip Clip, long Time)? Sample()
    {
        bool Video(Clip c) => c.Kind == ClipKind.Media && _s.Project.FindMedia(c.MediaId) is { HasVideo: true, IsMissing: false }
                              && _s.Sequence.FindTrackOf(c)?.Kind == TrackKind.Video;
        var c = _s.PrimaryClip is { } pc && Video(pc) ? pc
            : _s.Sequence.VideoTracks.SelectMany(t => t.Clips).Where(Video).OrderBy(x => x.Contains(_s.Playhead) ? 0 : 1).ThenBy(x => x.Start).FirstOrDefault();
        if (c == null) return null;
        long t = c.Contains(_s.Playhead) ? _s.Playhead : c.Start + c.Duration / 2;
        return (c, Core.Time.FrameRates.SnapToFrame(t, _s.Fps));
    }

    private string ThumbKey(Preset p) => _sampleKey + "|" + p.Id;

    private void RefreshSample()
    {
        string key = Sample() is { } s ? $"{s.Clip.Id}|{s.Clip.MediaId}|{s.Time}" : "none";
        if (key == _sampleKey) return;
        _sampleKey = key;
        RebuildTiles();
    }

    /// <summary>Renders the visible effect/look tiles that aren't cached yet, one after another, through the exporter.</summary>
    private async void RenderPending()
    {
        _renderCts?.Cancel();
        var cts = _renderCts = new CancellationTokenSource();
        if (_sampleKey == "") _sampleKey = Sample() is { } s0 ? $"{s0.Clip.Id}|{s0.Clip.MediaId}|{s0.Time}" : "none";
        var images = _tiles.Children.OfType<Border>().Select(b => FindImage(b)).Where(i => i is { Tag: Preset }).Cast<Image>().ToList();
        if (images.Count == 0) return;
        if (_s.Tools is not { } tools || Sample() is not { } sample)
        {
            _info.Text = "Select a video clip on the timeline to see these effects on your own footage.";
            return;
        }
        var st = _s.Project.Settings;
        int w = 256, h = Math.Max(2, (int)Math.Round(256.0 * st.Height / st.Width / 2) * 2);
        // A few at a time (each is one short FFmpeg run); awaits come back to the UI thread.
        using var gate = new SemaphoreSlim(3);
        await Task.WhenAll(images.Select(async image =>
        {
            var p = (Preset)image.Tag;
            string key = ThumbKey(p);
            if (_thumbs.TryGetValue(key, out var have)) { image.Source = have; return; }
            var snap = ProjectJson.DeepClone(_s.Project);
            foreach (var m in snap.Media) m.IsMissing = _s.Project.FindMedia(m.Id)?.IsMissing ?? false;
            var seq = snap.ActiveSequence;
            var clip = seq.FindClip(sample.Clip.Id);
            if (clip == null) return;
            foreach (var track in seq.Tracks) track.Clips.RemoveAll(c => c != clip);
            clip.FadeIn = 0; clip.FadeOut = 0;
            try
            {
                await gate.WaitAsync(cts.Token);
                try
                {
                    p.Apply?.Invoke(clip);
                    var png = await FrameRenderer.RenderPngAsync(tools, snap, seq, sample.Time, w, h, cts.Token);
                    if (cts.IsCancellationRequested) return;
                    ImageSource? src = null;
                    if (png != null)
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.StreamSource = new MemoryStream(png);
                        bmp.EndInit();
                        bmp.Freeze();
                        src = bmp;
                    }
                    _thumbs[key] = src;
                    image.Source = src;
                }
                finally { gate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { App.Log("GALLERY", $"{p.Id}: {ex.Message}"); _thumbs[key] = null; }
        }));
    }

    private static Image? FindImage(Border tile) =>
        tile.Child is StackPanel { Children: [Border { Child: Grid g }, ..] } ? g.Children.OfType<Image>().FirstOrDefault() : null;
}
