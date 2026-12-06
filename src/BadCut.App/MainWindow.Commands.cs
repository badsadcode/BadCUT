using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using BadCut.App.Dialogs;
using BadCut.App.Services;
using BadCut.Core.Model;
using Track = BadCut.Core.Model.Track;
using BadCut.Core.Serialization;
using BadCut.Core.Time;
using BadCut.Timeline;

namespace BadCut.App;

public partial class MainWindow
{
    private List<(Guid TrackId, Clip Clip)> _clipboard = [];
    private ToggleButton _snapToggle = null!, _rippleToggle = null!, _groupToggle = null!, _loopToggle = null!;

    private bool HasSelection() => _s.SelectedClipIds.Count > 0;

    private void BuildCommands()
    {
        var c = _commands;
        // File
        c.Add("file.new", "New project", "File", "Ctrl+N", NewProject);
        c.Add("file.open", "Open project…", "File", "Ctrl+O", OpenProjectDialog);
        c.Add("file.save", "Save", "File", "Ctrl+S", () => SaveProject(false));
        c.Add("file.saveas", "Save as…", "File", "Ctrl+Shift+S", () => SaveProject(true));
        c.Add("file.import", "Import media…", "File", "Ctrl+I", ImportDialog, () => _s.Tools != null);
        c.Add("file.export", "Export / render…", "File", "Ctrl+M", ShowExportDialog, () => _s.Tools != null);
        c.Add("tools.captions", "Auto-captions (speech to text)…", "Tools", "Ctrl+Shift+T", AutoCaptions, () => _s.Tools != null);
        c.Add("tools.storage", "Storage (where BadCUT keeps its files)…", "Tools", null, ChooseStorage);
        c.Add("tools.speechengine", "Speech engine for auto-captions (where it is)…", "Tools", null, ChooseSpeechEngine);
        c.Add("file.exportsrt", "Export captions (SRT)…", "File", null, ExportCaptions);
        c.Add("file.importsrt", "Import captions (SRT)…", "File", null, ImportCaptions);
        c.Add("file.exportframe", "Export current frame as PNG…", "File", "Ctrl+Shift+E", ExportFrame, () => _s.Tools != null);
        c.Add("file.relink", "Relink missing media (search folder)…", "File", null, RelinkMissing);
        c.Add("file.collect", "Collect media into folder (archive)…", "File", null, CollectMedia);
        c.Add("file.exit", "Exit", "File", null, Close);

        // Edit
        c.Add("edit.undo", "Undo", "Edit", "Ctrl+Z", () => { if (!Timeline.CancelDrag()) _s.History.Undo(); }, () => _s.History.CanUndo);
        c.Add("edit.redo", "Redo", "Edit", "Ctrl+Y", () => _s.History.Redo(), () => _s.History.CanRedo);
        c.Add("edit.redo2", "Redo (alternate)", "Edit", "Ctrl+Shift+Z", () => _s.History.Redo(), () => _s.History.CanRedo);
        c.Add("edit.cut", "Cut", "Edit", "Ctrl+X", () => { CopySelection(); DeleteSelection(ripple: _s.RippleEnabled); }, HasSelection);
        c.Add("edit.copy", "Copy", "Edit", "Ctrl+C", CopySelection, HasSelection);
        c.Add("edit.paste", "Paste at playhead", "Edit", "Ctrl+V", Paste, () => _clipboard.Count > 0);
        c.Add("edit.delete", "Delete", "Edit", "Delete", () => DeleteSelection(ripple: _s.RippleEnabled), HasSelection);
        c.Add("edit.rippledelete", "Ripple delete", "Edit", "Shift+Delete", () => DeleteSelection(ripple: true), HasSelection);
        c.Add("edit.split", "Split at playhead", "Edit", "S", SplitAtPlayhead);
        c.Add("edit.duplicate", "Duplicate", "Edit", "Ctrl+D", () =>
        {
            var ids = _s.SelectedClipIds.ToList();
            List<Clip> created = [];
            _s.Execute("Duplicate", p => created = EditOps.Duplicate(p.ActiveSequence, p.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id)).ToList()));
            _s.Select(created);
        }, HasSelection);
        c.Add("edit.selectall", "Select all clips", "Edit", "Ctrl+A", () => _s.Select(_s.Sequence.AllClips, includeLinked: false));
        c.Add("edit.deselect", "Deselect", "Edit", "Escape", () => { if (!Timeline.CancelDrag()) _s.ClearSelection(); });
        c.Add("edit.unlink", "Ungroup", "Edit", "Ctrl+G", () =>
        {
            var ids = _s.SelectedClipIds.ToList();
            _s.Execute("Ungroup", p => EditOps.Unlink(p.ActiveSequence, p.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id))));
            SetStatus("Ungrouped: clips now move on their own");
        }, () => _s.SelectedClips.Any(x => x.LinkGroup != null)).AliasGestures.Add(new Shortcut(Key.U, ModifierKeys.None));
        c.Add("edit.group", "Group selected clips", "Edit", "G", () =>
        {
            var ids = _s.SelectedClipIds.ToList();
            _s.Execute("Group", p => EditOps.Group(p.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id))));
            SetStatus($"Grouped {ids.Count} clips: they now move, trim and split together");
        }, () => _s.SelectedClipIds.Count > 1);
        c.Add("edit.ignoregrouping", "Ignore grouping (edit grouped clips on their own)", "Edit", "Ctrl+Shift+G", () =>
        {
            _s.GroupingEnabled = !_s.GroupingEnabled;
            SetStatus(_s.GroupingEnabled ? "Grouping on: grouped clips move together" : "Ignoring grouping: clips move on their own (Ctrl+Shift+G to turn back on)");
        });
        c.Add("edit.pancrop", "Pan/Crop…", "Edit", null, () => { if (_s.PrimaryClip is { } pc) OpenPanCrop(pc.Id); },
            () => _s.PrimaryClip is { Kind: ClipKind.Media } pc && _s.Project.FindMedia(pc.MediaId) is { HasVideo: true });
        c.Add("edit.reverse", "Reverse clip", "Edit", null, () =>
        {
            var ids = _s.SelectedClipIds.ToList();
            _s.Execute("Reverse", p => { foreach (var x in p.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id))) x.Reverse = !x.Reverse; });
        }, HasSelection);
        c.Add("edit.trimstart", "Trim clip start to playhead", "Edit", "Alt+OemOpenBrackets", () => TrimToPlayhead(start: true), HasSelection);
        c.Add("edit.trimend", "Trim clip end to playhead", "Edit", "Alt+OemCloseBrackets", () => TrimToPlayhead(start: false), HasSelection);

        // Insert
        c.Add("insert.title", "Insert title at playhead", "Insert", "Ctrl+T", InsertTitle);
        c.Add("insert.solid", "Insert solid colour at playhead", "Insert", null, InsertSolid);
        c.Add("insert.marker", "Add marker at playhead", "Insert", "M", () => _s.Execute("Add marker", p => EditOps.AddMarker(p.ActiveSequence, _s.Playhead)));
        c.Add("insert.region", "Add named region from loop range", "Insert", "R", AddRegionFromLoop, () => _s.Sequence.LoopEnd > _s.Sequence.LoopStart);
        c.Add("insert.loopin", "Set loop start at playhead", "Insert", "I", () => _s.Execute("Loop start", p => { var q = p.ActiveSequence; q.LoopStart = _s.Playhead; if (q.LoopEnd <= _s.Playhead) q.LoopEnd = null; }));
        c.Add("insert.loopout", "Set loop end at playhead", "Insert", "O", () => _s.Execute("Loop end", p => { var q = p.ActiveSequence; q.LoopEnd = _s.Playhead; q.LoopStart ??= 0; if (q.LoopStart >= q.LoopEnd) q.LoopStart = 0; }));
        c.Add("insert.clearloop", "Clear time selection", "Insert", "Ctrl+Shift+A", () => _s.Execute("Clear loop", p => { p.ActiveSequence.LoopStart = null; p.ActiveSequence.LoopEnd = null; }));
        c.Add("insert.videotrack", "Add video track", "Insert", "Ctrl+Shift+Q", () => _s.Execute("Add video track", p => EditOps.AddTrack(p.ActiveSequence, TrackKind.Video)));
        c.Add("insert.audiotrack", "Add audio track", "Insert", "Ctrl+Q", () => _s.Execute("Add audio track", p => EditOps.AddTrack(p.ActiveSequence, TrackKind.Audio)));
        c.Add("insert.deletetrack", "Delete selected track", "Insert", null, DeleteSelectedTrack, () => _s.SelectedTrackId != null);

        // Playback
        c.Add("play.toggle", "Play / pause", "Playback", "Space", TogglePlayback);
        c.Add("play.stop", "Stop (return to start position)", "Playback", "K", StopAndReturn);
        c.Add("play.play", "Play", "Playback", "L", () => { if (!_playing) TogglePlayback(); });
        c.Add("play.back", "Back 1 second", "Playback", "J", () => _s.Playhead -= Flicks.PerSecond);
        c.Add("play.start", "Go to start", "Playback", "Home", () => _s.Playhead = 0);
        c.Add("play.end", "Go to end", "Playback", "End", () => _s.Playhead = _s.Sequence.Duration);
        c.Add("play.prevframe", "Previous frame", "Playback", "Left", () => _s.SeekFrame(-1));
        c.Add("play.nextframe", "Next frame", "Playback", "Right", () => _s.SeekFrame(1));
        c.Add("play.prevedit", "Previous edit point", "Playback", "Ctrl+Left", () => JumpEdit(-1));
        c.Add("play.nextedit", "Next edit point", "Playback", "Ctrl+Right", () => JumpEdit(1));
        c.Add("play.loop", "Toggle loop playback", "Playback", "Q", () => { _loopPlayback = !_loopPlayback; UpdateToggleButtons(); });
        c.Add("play.prerender", "Prerender preview for playback", "Playback", "Shift+B", () => _ = EnsurePrerenderAsync(false), () => _s.Tools != null);

        // Timeline / view
        c.Add("audio.duck", "Auto-duck music under voice…", "Timeline", "Ctrl+Shift+D", AutoDuckMusic, () => _s.Tools != null);
        c.Add("timeline.snap", "Toggle snapping", "Timeline", "F8", () => _s.SnapEnabled = !_s.SnapEnabled);
        c.Add("timeline.ripple", "Toggle auto-ripple", "Timeline", "Ctrl+L", () => _s.RippleEnabled = !_s.RippleEnabled);
        c.Add("timeline.ripplescope", "Ripple affects all tracks (toggle)", "Timeline", null, () => { _settings.RippleAllTracks = !_settings.RippleAllTracks; UpdateToggleButtons(); SetStatus(_settings.RippleAllTracks ? "Ripple: all tracks (locked tracks protected)" : "Ripple: affected tracks only"); });
        c.Add("view.zoomin", "Zoom in", "View", "Up", () => Timeline.ZoomAround(Timeline.X(_s.Playhead), 1.4));
        c.Add("view.zoomout", "Zoom out", "View", "Down", () => Timeline.ZoomAround(Timeline.X(_s.Playhead), 1 / 1.4));
        c.Add("view.fit", "Zoom to fit project", "View", "Ctrl+Shift+F", Timeline.ZoomToFit);
        c.Add("view.palette", "Command palette", "View", "Ctrl+Shift+P", ShowPalette);
        c.Add("view.fullscreen", "Full-screen preview (other monitor)", "View", "F11", ShowFullscreenPreview);
        c.Add("view.popout", "Pop out preview window", "View", "Shift+F11", TogglePreviewPopout);
        c.Add("view.quality.full", "Preview quality: Full", "View", null, () => SetQuality(1));
        c.Add("view.quality.half", "Preview quality: Half", "View", null, () => SetQuality(2));
        c.Add("view.quality.quarter", "Preview quality: Quarter", "View", null, () => SetQuality(4));
        c.Add("view.resetlayout", "Reset panel layout", "View", null, () =>
        {
            DockAll();
            LeftCol.Width = new GridLength(470); RightCol.Width = new GridLength(420); TimelineRow.Height = new GridLength(360);
        });

        // Tools / help
        c.Add("tools.cleancache", "Clean cache (thumbnails, waveforms, previews)", "Tools", null, () =>
        {
            if (MessageBox.Show(this, $"Delete everything in\n{_s.Cache.Root}?\n\nOnly regenerable cache files are removed; your media and projects are untouched.", "Clean cache", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            _s.Cache.Clear();
            UpdateCacheText();
            SetStatus("Cache cleaned");
        });
        c.Add("tools.diagnostics", "Performance & hardware diagnostics", "Tools", null, ShowDiagnostics);
        c.Add("tools.keybindings", "Customize keyboard shortcuts (opens keybindings.json)", "Tools", null, () =>
        {
            if (!File.Exists(CommandRegistry.KeybindingsPath)) _commands.WriteTemplate();
            Process.Start(new ProcessStartInfo(CommandRegistry.KeybindingsPath) { UseShellExecute = true });
            SetStatus("Edit keybindings.json and restart BadCUT to apply.");
        });
        c.Add("tools.logs", "Open log folder", "Tools", null, () => Process.Start(new ProcessStartInfo(App.LogDir) { UseShellExecute = true }));
        c.Add("help.shortcuts", "Keyboard shortcuts", "Help", "F1", ShowShortcuts);
        c.Add("help.about", "About BadCUT", "Help", null, () => MessageBox.Show(this,
            $"BadCUT v{App.Version}\nA Bad Ideas Works production.\n\nNon-destructive NLE for game trailers, devlogs and everyday editing.\nRendering powered by FFmpeg (see THIRD-PARTY-NOTICES).\n\nNo login, no cloud, no telemetry.\n\nCopyright (C) 2026 Bad Ideas Works. Free software under the GNU GPL v3 or later:\nyou may share and change it under its terms (see LICENSE). It comes with NO WARRANTY.\nSource: github.com/badsadcode/BadCUT",
            "About BadCUT", MessageBoxButton.OK, MessageBoxImage.Information));
    }

    private void BuildMenus()
    {
        MenuItem Top(string header) { var m = new MenuItem { Header = header }; MainMenu.Items.Add(m); return m; }
        MenuItem Item(MenuItem parent, string id)
        {
            var cmd = _commands[id];
            var mi = new MenuItem { Header = cmd.Title, InputGestureText = cmd.GestureText };
            mi.Click += (_, _) => _commands.Run(id);
            parent.SubmenuOpened += (_, _) => mi.IsEnabled = cmd.CanExecute?.Invoke() ?? true;
            parent.Items.Add(mi);
            return mi;
        }
        void Sep(MenuItem m) => m.Items.Add(new Separator());

        var file = Top("_File");
        Item(file, "file.new"); Item(file, "file.open");
        var recent = new MenuItem { Header = "Recent projects" };
        file.Items.Add(recent);
        file.SubmenuOpened += (_, _) =>
        {
            recent.Items.Clear();
            foreach (var path in _settings.RecentProjects)
            {
                var mi = new MenuItem { Header = Path.GetFileName(path), ToolTip = path, IsEnabled = File.Exists(path) };
                mi.Click += (_, _) => { if (ConfirmDiscardChanges()) OpenProject(path); };
                recent.Items.Add(mi);
            }
            if (recent.Items.Count == 0) recent.Items.Add(new MenuItem { Header = "(none yet)", IsEnabled = false });
        };
        Sep(file); Item(file, "file.save"); Item(file, "file.saveas");
        Sep(file); Item(file, "file.import"); Item(file, "file.relink"); Item(file, "file.collect");
        Sep(file); Item(file, "file.export"); Item(file, "file.exportframe"); Item(file, "file.exportsrt"); Item(file, "file.importsrt");
        Sep(file); Item(file, "file.exit");

        var edit = Top("_Edit");
        var undo = Item(edit, "edit.undo");
        var redo = Item(edit, "edit.redo");
        edit.SubmenuOpened += (_, _) =>
        {
            undo.Header = _s.History.UndoLabel is string u ? $"Undo {u}" : "Undo";
            redo.Header = _s.History.RedoLabel is string r ? $"Redo {r}" : "Redo";
        };
        Sep(edit);
        foreach (var id in new[] { "edit.cut", "edit.copy", "edit.paste", "edit.duplicate", "edit.delete", "edit.rippledelete" }) Item(edit, id);
        Sep(edit);
        foreach (var id in new[] { "edit.split", "edit.trimstart", "edit.trimend", "edit.reverse", "edit.pancrop", "edit.group", "edit.unlink", "edit.ignoregrouping", "edit.selectall" }) Item(edit, id);

        var view = Top("_View");
        foreach (var id in new[] { "view.zoomin", "view.zoomout", "view.fit" }) Item(view, id);
        Sep(view);
        foreach (var id in new[] { "view.quality.full", "view.quality.half", "view.quality.quarter", "view.fullscreen", "view.popout" }) Item(view, id);
        Sep(view); BuildPanelsMenu(view); Item(view, "view.palette"); Item(view, "view.resetlayout");

        var insert = Top("_Insert");
        foreach (var id in new[] { "insert.title", "insert.solid", "insert.marker", "insert.region" }) Item(insert, id);
        Sep(insert);
        foreach (var id in new[] { "insert.videotrack", "insert.audiotrack", "insert.deletetrack" }) Item(insert, id);

        var tools = Top("_Tools");
        Item(tools, "tools.captions"); Item(tools, "tools.speechengine"); Sep(tools);
        Item(tools, "tools.storage");
        foreach (var id in new[] { "tools.diagnostics", "tools.cleancache", "tools.keybindings", "tools.logs" }) Item(tools, id);

        var play = Top("_Playback");
        foreach (var id in new[] { "play.toggle", "play.stop", "play.start", "play.end", "play.prevframe", "play.nextframe", "play.prevedit", "play.nextedit", "play.loop", "play.prerender" }) Item(play, id);
        Sep(play);
        foreach (var id in new[] { "insert.loopin", "insert.loopout", "insert.clearloop" }) Item(play, id);

        var tl = Top("_Timeline");
        foreach (var id in new[] { "timeline.snap", "timeline.ripple", "timeline.ripplescope" }) Item(tl, id);
        Sep(tl); Item(tl, "audio.duck");

        var help = Top("_Help");
        Item(help, "help.shortcuts"); Item(help, "help.about");
    }

    private Button IconButton(string glyph, string commandId, string? tooltip = null)
    {
        var cmd = _commands[commandId];
        var b = new Button { Content = new TextBlock { Text = glyph, Style = (Style)FindResource("Icon"), FontSize = 15 }, Width = 34, Height = 30, Padding = new Thickness(0) };
        b.ToolTip = (tooltip ?? cmd.Title) + (cmd.GestureText.Length > 0 ? $"  ({cmd.GestureText})" : "");
        b.Click += (_, _) => _commands.Run(commandId);
        return b;
    }

    private static Border ToolbarSeparator() => new() { Width = 1, Height = 20, Margin = new Thickness(8, 0, 8, 0), Background = (System.Windows.Media.Brush)Application.Current.Resources["Bg4"] };

    private void BuildToolbar()
    {
        var t = Toolbar.Children;
        t.Add(IconButton("\uE8A5", "file.new"));
        t.Add(IconButton("\uE8E5", "file.open"));
        t.Add(IconButton("\uE74E", "file.save"));
        t.Add(ToolbarSeparator());
        t.Add(IconButton("\uE7A7", "edit.undo"));
        t.Add(IconButton("\uE7A6", "edit.redo"));
        t.Add(ToolbarSeparator());
        t.Add(IconButton("\uE8C6", "edit.split", "Split at playhead"));
        t.Add(IconButton("\uE74D", "edit.delete"));
        t.Add(IconButton("\uE8C8", "edit.copy"));
        t.Add(IconButton("\uE77F", "edit.paste"));
        t.Add(IconButton("\uE8D2", "insert.title"));
        t.Add(IconButton("\uE7C1", "insert.marker"));
        t.Add(ToolbarSeparator());
        _snapToggle = new ToggleButton { Content = Label("\uE8EC", "Snap"), ToolTip = "Snapping to frames, clip edges, markers and playhead (F8)", Margin = new Thickness(0, 0, 4, 0) };
        _snapToggle.Click += (_, _) => _s.SnapEnabled = _snapToggle.IsChecked == true;
        _rippleToggle = new ToggleButton { Content = Label("\uE8AB", "Ripple"), ToolTip = "Auto-ripple: deletes and end-trims close gaps (Ctrl+L). Locked tracks never move." };
        _rippleToggle.Click += (_, _) => _s.RippleEnabled = _rippleToggle.IsChecked == true;
        _groupToggle = new ToggleButton { Content = Label("\uE71B", "Groups"), ToolTip = "Grouped clips move, trim and split together. Off = ignore grouping (Ctrl+Shift+G). G groups, Ctrl+G ungroups.", Margin = new Thickness(4, 0, 0, 0) };
        _groupToggle.Click += (_, _) => _s.GroupingEnabled = _groupToggle.IsChecked == true;
        t.Add(_snapToggle);
        t.Add(_rippleToggle);
        t.Add(_groupToggle);
        t.Add(ToolbarSeparator());
        var quality = new ComboBox { Width = 120, ItemsSource = new[] { "Full (Preview)", "1/2 (Preview)", "1/4 (Preview)" }, ToolTip = "Preview resolution" };
        quality.SelectedIndex = _preview.QualityDivisor switch { 1 => 0, 4 => 2, _ => 1 };
        quality.SelectionChanged += (_, _) => SetQuality(quality.SelectedIndex switch { 0 => 1, 2 => 4, _ => 2 });
        t.Add(quality);
        t.Add(ToolbarSeparator());
        t.Add(IconButton("\uE740", "view.fullscreen"));
        ExportButton.Click += (_, _) => _commands.Run("file.export");
        PaletteButton.Click += (_, _) => ShowPalette();
    }

    private static StackPanel Label(string glyph, string text)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock { Text = glyph, Style = (Style)Application.Current.Resources["Icon"], FontSize = 13, Margin = new Thickness(0, 0, 6, 0) });
        sp.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        return sp;
    }

    private void BuildTimelineTools()
    {
        var t = TimelineTools.Children;
        t.Add(IconButton("\uE8C6", "edit.split"));
        t.Add(IconButton("\uE74D", "edit.rippledelete", "Ripple delete"));
        t.Add(IconButton("\uE8D2", "insert.title"));
        t.Add(IconButton("\uE7C1", "insert.marker"));
        t.Add(ToolbarSeparator());
        t.Add(IconButton("\uE714", "insert.videotrack"));
        t.Add(IconButton("\uE8D6", "insert.audiotrack"));
        var z = TimelineZoom.Children;
        z.Add(IconButton("\uE71F", "view.zoomout"));
        z.Add(IconButton("\uE71E", "view.zoomin"));
        z.Add(IconButton("\uE9A6", "view.fit"));
        Timeline.ContextRequested += ShowTimelineContextMenu;
        Timeline.MarkerEditRequested += m =>
        {
            var name = InputDialog.Ask(this, "Rename marker", "Marker name (leave empty to delete):", m.Name);
            if (name == null) return;
            var id = m.Id;
            _s.Execute(name.Length == 0 ? "Delete marker" : "Rename marker", p =>
            {
                var mk = p.ActiveSequence.Markers.First(x => x.Id == id);
                if (name.Length == 0) p.ActiveSequence.Markers.Remove(mk); else mk.Name = name;
            });
        };
    }

    private void UpdateToggleButtons()
    {
        _snapToggle.IsChecked = _s.SnapEnabled;
        _rippleToggle.IsChecked = _s.RippleEnabled;
        _groupToggle.IsChecked = _s.GroupingEnabled;
        Timeline.InvalidateVisual();       // group badges dim while grouping is ignored
        if (_loopToggle != null) _loopToggle.IsChecked = _loopPlayback;
        _rippleToggle.ToolTip = $"Auto-ripple (Ctrl+L) — scope: {(_settings.RippleAllTracks ? "all tracks" : "affected tracks")}. Locked tracks never move.";
    }

    private void SetQuality(int divisor)
    {
        _preview.QualityDivisor = divisor;
        _preview.RequestFrame();
    }

    private void ShowTimelineContextMenu(Clip? clip, Track? track, Point p)
    {
        var menu = new ContextMenu();
        void Add(string id, string? header = null)
        {
            var cmd = _commands[id];
            var mi = new MenuItem { Header = header ?? cmd.Title, InputGestureText = cmd.GestureText, IsEnabled = cmd.CanExecute?.Invoke() ?? true };
            mi.Click += (_, _) => _commands.Run(id);
            menu.Items.Add(mi);
        }
        if (clip != null)
        {
            foreach (var id in new[] { "edit.split", "edit.cut", "edit.copy", "edit.duplicate", "edit.delete", "edit.rippledelete" }) Add(id);
            if (clip.Kind == ClipKind.Media && _s.Project.FindMedia(clip.MediaId) is { } clipMedia && clipMedia.Kind != MediaKind.Image)
            {
                var trim = new MenuItem { Header = "Open in Trimmer" };
                trim.Click += (_, _) => OpenInTrimmer(clipMedia, new TrimRange(clip.SourceIn, clip.SourceIn + clip.SourceLength));
                menu.Items.Add(trim);
            }
            menu.Items.Add(new Separator());
            Add("edit.reverse");
            foreach (bool fadeIn in new[] { true, false })
            {
                var env = ClipTiming.GetEnvelope(track!, clip);
                bool audio = track!.Kind == TrackKind.Audio;
                FadeCurve now = fadeIn ? (audio ? ClipTiming.AudioInCurve(clip, env) : ClipTiming.VideoInCurve(clip, env))
                                       : (audio ? ClipTiming.AudioOutCurve(clip, env) : ClipTiming.VideoOutCurve(clip));
                var sub = new MenuItem { Header = fadeIn ? "Fade-in curve" : "Fade-out curve" };
                foreach (var curve in Enum.GetValues<FadeCurve>())
                {
                    var icon = new System.Windows.Shapes.Path { Data = Controls.TimelineView.CurveIcon(curve, fadeIn), Stroke = System.Windows.Media.Brushes.White, StrokeThickness = 1.4, Width = 22, Height = 14 };
                    icon.Margin = new Thickness(0, 0, 10, 0);
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    var head = new StackPanel { Orientation = Orientation.Horizontal };          // the dark theme's menus have no icon slot
                    head.Children.Add(icon);
                    head.Children.Add(new TextBlock { Text = Controls.TimelineView.CurveLabel(curve), VerticalAlignment = VerticalAlignment.Center });
                    var mi = new MenuItem { Header = head, IsChecked = curve == now };
                    var picked = curve;
                    mi.Click += (_, _) =>
                    {
                        var ids = _s.SelectedClipIds.ToList();
                        _s.Execute((fadeIn ? "Fade-in curve: " : "Fade-out curve: ") + picked, p =>
                        {
                            foreach (var x in p.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id)))
                                if (fadeIn) x.FadeInCurve = picked; else x.FadeOutCurve = picked;
                        });
                    };
                    sub.Items.Add(mi);
                }
                menu.Items.Add(sub);
            }
            if (track?.Kind == TrackKind.Video && clip.Kind == ClipKind.Media) Add("edit.pancrop");
            var speed = new MenuItem { Header = "Playback rate" };
            foreach (var v in new[] { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 4.0 })
            {
                var mi = new MenuItem { Header = $"{v}×", IsChecked = Math.Abs(clip.Speed - v) < 1e-6 };
                mi.Click += (_, _) =>
                {
                    var ids = _s.SelectedClipIds.ToList();
                    _s.Execute($"Speed {v}×", pr => { foreach (var x in pr.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id))) EditOps.SetSpeed(pr, x, v); });
                };
                speed.Items.Add(mi);
            }
            menu.Items.Add(speed);
            var fades = new MenuItem { Header = "Fades" };
            foreach (var (label, sec) in new[] { ("No fades", 0.0), ("0.5 s in/out", 0.5), ("1 s in/out", 1.0), ("2 s in/out", 2.0) })
            {
                var mi = new MenuItem { Header = label };
                mi.Click += (_, _) =>
                {
                    var ids = _s.SelectedClipIds.ToList();
                    _s.Execute("Fades", pr => { foreach (var x in pr.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id))) { x.FadeIn = 0; x.FadeOut = 0; EditOps.SetFadeIn(x, Flicks.FromSeconds(sec)); EditOps.SetFadeOut(x, Flicks.FromSeconds(sec)); } });
                };
                fades.Items.Add(mi);
            }
            menu.Items.Add(fades);
            var framing = new MenuItem { Header = "Framing" };
            foreach (var (label, fit) in new (string, FrameFit?)[] { ("Fit: whole picture, bars", FrameFit.Fit), ("Fill: cover frame, crop", FrameFit.Fill), ("Blur: whole picture, blurred backdrop", FrameFit.Blur), ("Project default", null) })
            {
                var mi = new MenuItem { Header = label };
                mi.Click += (_, _) =>
                {
                    var ids = _s.SelectedClipIds.ToList();
                    _s.Execute(fit == null ? "Framing: project default" : $"Framing: {fit}", pr =>
                    {
                        foreach (var x in pr.ActiveSequence.AllClips.Where(x => ids.Contains(x.Id) && x.Kind == ClipKind.Media && pr.ActiveSequence.FindTrackOf(x)?.Kind == TrackKind.Video))
                            x.Fit = fit;
                    });
                };
                framing.Items.Add(mi);
            }
            menu.Items.Add(framing);
            menu.Items.Add(new Separator());
            Add("edit.group"); Add("edit.unlink"); Add("edit.ignoregrouping");
            var media = _s.Project.FindMedia(clip.MediaId);
            if (media != null)
            {
                var show = new MenuItem { Header = "Show media in bin" };
                show.Click += (_, _) => { ShowPanel((TabItem)LeftTabs.Items[0], activateWindow: true); MediaList.SelectedItem = MediaList.Items.Cast<MediaItem>().FirstOrDefault(m => m.Asset.Id == media.Id); MediaList.ScrollIntoView(MediaList.SelectedItem); };
                menu.Items.Add(show);
            }
        }
        else
        {
            Add("edit.paste");
            Add("insert.title");
            Add("insert.marker");
            menu.Items.Add(new Separator());
            Add("insert.videotrack");
            Add("insert.audiotrack");
            if (track != null)
            {
                _s.SelectTrack(track);
                Add("insert.deletetrack", $"Delete track '{track.Name}'");
                var colour = new MenuItem { Header = $"Track colour" };
                Guid trackId = track.Id;
                colour.Items.Add(new MenuItem
                {
                    Header = Controls.ColorSwatches.Panel(track.Color, hex => { menu.IsOpen = false; _s.Execute("Track colour", p => p.ActiveSequence.FindTrack(trackId)!.Color = hex); }),
                    StaysOpenOnClick = true,
                });
                menu.Items.Add(colour);
                if (track.Kind == TrackKind.Audio) { menu.Items.Add(new Separator()); Add("audio.duck", $"Auto-duck '{track.Name}' under voice…"); }
            }
        }
        menu.PlacementTarget = Timeline;
        menu.IsOpen = true;
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool inText = Keyboard.FocusedElement is TextBox;
        if (inText)
        {
            // Let text boxes keep their keys; only a few global shortcuts pass through.
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.S or Key.M) { /* fall through */ }
            else return;
        }
        if (Keyboard.FocusedElement is ComboBox or ComboBoxItem && e.Key is Key.Up or Key.Down or Key.Enter) return;
        if (TrimmerActive && TrimmerPanel.HandleKey(e.Key, Keyboard.Modifiers)) { e.Handled = true; return; }
        var cmd = _commands.Match(e);
        if (cmd == null) return;
        if (cmd.CanExecute?.Invoke() ?? true) cmd.Execute();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ edit helpers
    private void SplitAtPlayhead()
    {
        long t = FrameRates.SnapToFrame(_s.Playhead, _s.Fps);
        var ids = _s.SelectedClipIds.ToList();
        bool any = false;
        _s.Execute("Split", p =>
        {
            var seq = p.ActiveSequence;
            // Split the selection if it is under the playhead, otherwise everything under the playhead (Vegas behaviour).
            var selected = seq.AllClips.Where(c => ids.Contains(c.Id) && c.Contains(t)).ToList();
            any = EditOps.Split(seq, t, selected.Count > 0 ? selected : null, includeLinked: _s.GroupingEnabled).Count > 0;
        });
        if (!any) SetStatus("Nothing to split under the playhead");
    }

    private void DeleteSelection(bool ripple)
    {
        var ids = _s.SelectedClipIds.ToList();
        _s.Execute(ripple ? "Ripple delete" : "Delete", p =>
        {
            var seq = p.ActiveSequence;
            var clips = seq.AllClips.Where(c => ids.Contains(c.Id)).ToList();
            if (ripple) EditOps.RippleDelete(seq, clips, _s.RippleScope); else EditOps.Delete(seq, clips);
        });
        if (_s.Sequence.AllClips.Any(c => ids.Contains(c.Id))) SetStatus("Some clips are on locked tracks and were not deleted", warn: true);
    }

    private void CopySelection()
    {
        _clipboard = _s.SelectedClips.Select(c => (_s.Sequence.FindTrackOf(c)!.Id, ProjectJson.DeepClone(c))).ToList();
        SetStatus($"Copied {_clipboard.Count} clip(s)");
    }

    private void Paste()
    {
        if (_clipboard.Count == 0) return;
        long offset = _s.Playhead - _clipboard.Min(x => x.Clip.Start);
        List<Clip> created = [];
        var items = _clipboard;
        _s.Execute("Paste", p =>
        {
            var seq = p.ActiveSequence;
            var pairs = items.Select(x => (Track: seq.FindTrack(x.TrackId), x.Clip)).Where(x => x.Track != null).Select(x => (x.Track!, x.Clip));
            created = EditOps.PasteCopies(seq, pairs, offset);
        });
        _s.Select(created);
    }

    private void TrimToPlayhead(bool start)
    {
        var ids = _s.SelectedClipIds.ToList();
        long t = _s.Playhead;
        _s.Execute(start ? "Trim start" : "Trim end", p =>
        {
            foreach (var c in p.ActiveSequence.AllClips.Where(c => ids.Contains(c.Id) && c.Contains(t)).ToList())
                if (start) EditOps.TrimStart(p, c, t); else EditOps.TrimEnd(p, c, t);
        });
    }

    private void JumpEdit(int dir)
    {
        var pts = _s.Sequence.AllClips.SelectMany(c => new[] { c.Start, c.End }).Concat(_s.Sequence.Markers.Select(m => m.Position)).Append(0).Distinct().OrderBy(x => x).ToList();
        long now = _s.Playhead;
        long? target = dir > 0 ? pts.FirstOrDefault(x => x > now, -1) : pts.LastOrDefault(x => x < now, -1);
        if (target is long tv && tv >= 0) { _s.Playhead = tv; Timeline.EnsureVisible(tv); }
    }

    private Track? TopVideoTrack() => _s.Sequence.VideoTracks.FirstOrDefault(t => !t.Locked);

    private void InsertTitle()
    {
        long t = FrameRates.SnapToFrame(_s.Playhead, _s.Fps);
        var trackId = TopVideoTrack()?.Id;
        if (trackId == null) { SetStatus("No unlocked video track for the title", warn: true); return; }
        Clip? created = null;
        _s.Execute("Insert title", p =>
        {
            var seq = p.ActiveSequence;
            created = new Clip { Kind = ClipKind.Title, Name = "Title", Start = t, Duration = Flicks.PerSecond * 4, FadeIn = Flicks.PerSecond / 2, FadeOut = Flicks.PerSecond / 2, Title = new TitleSettings { Text = "Your Title" } };
            EditOps.AddClip(seq, seq.FindTrack(trackId.Value)!, created);
        });
        if (created != null) _s.Select([created]);
        ShowInspector();
    }

    private void InsertSolid()
    {
        long t = FrameRates.SnapToFrame(_s.Playhead, _s.Fps);
        var trackId = _s.Sequence.VideoTracks.LastOrDefault(t => !t.Locked)?.Id;
        if (trackId == null) return;
        _s.Execute("Insert solid colour", p =>
            EditOps.AddClip(p.ActiveSequence, p.ActiveSequence.FindTrack(trackId.Value)!, new Clip { Kind = ClipKind.SolidColor, Name = "Black", SolidColor = "#000000", Start = t, Duration = Flicks.PerSecond * 3 }));
    }

    private void AddRegionFromLoop()
    {
        var seq = _s.Sequence;
        if (seq.LoopStart is not long a || seq.LoopEnd is not long b || b <= a) return;
        var name = InputDialog.Ask(this, "Named region", "Region name (used for batch export):", $"Region {seq.Regions.Count + 1}");
        if (string.IsNullOrWhiteSpace(name)) return;
        _s.Execute("Add region", p => p.ActiveSequence.Regions.Add(new Region { Start = a, End = b, Name = name }));
    }

    private void DeleteSelectedTrack()
    {
        if (_s.SelectedTrackId is not Guid id || _s.Sequence.FindTrack(id) is not { } t) return;
        if (t.Clips.Count > 0 && MessageBox.Show(this, $"Delete track '{t.Name}' and its {t.Clips.Count} clip(s)?", "Delete track", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _s.Execute("Delete track", p => p.ActiveSequence.Tracks.RemoveAll(x => x.Id == id));
    }

    private void ShowPalette()
    {
        var id = CommandPalette.Show(this, _commands.All.Where(c => c.CanExecute?.Invoke() ?? true));
        if (id != null) _commands.Run(id);
    }

    private void ShowShortcuts()
    {
        var lines = _commands.All.Where(c => c.Gesture != null).GroupBy(c => c.Category)
            .Select(g => g.Key + "\n" + string.Join("\n", g.Select(c => $"    {c.GestureText,-16} {c.Title}")));
        string mouse = "Mouse\n    Wheel            Zoom around cursor\n    Shift+Wheel      Scroll timeline\n    Ctrl+Wheel       Scroll tracks\n    Middle-drag      Pan timeline\n    Drag clip edge   Trim (past media end = loop)\n    Ctrl+click       Add/remove from selection\n    Shift+click      Select range\n    Ctrl+drag edge   Change speed (stretch)\n    Shift+drag edge  Roll edit (adjacent clips)\n    Alt+drag clip    Slip\n    Ctrl+Alt+drag    Slide\n    Drag top corner  Fade in / out\n    Drag level line  Opacity / clip gain\n    Shift+drag ruler Set loop region\n    Overlap clips    Crossfade";
        TextViewer.Show(this, "Keyboard shortcuts", string.Join("\n\n", lines) + "\n\n" + mouse + $"\n\nCustomize: Tools › Customize keyboard shortcuts\n{CommandRegistry.KeybindingsPath}");
    }
}
