using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using BadCut.App.Dialogs;
using BadCut.Core.Model;
using Track = BadCut.Core.Model.Track;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;

namespace BadCut.App;

public partial class MainWindow
{
    // ------------------------------------------------------------------ effects & generators gallery
    private Controls.PresetGallery _gallery = null!;

    private void BuildEffectsPanel()
    {
        _gallery = new Controls.PresetGallery(_s, p => UsePreset(p));
        EffectsHost.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        EffectsHost.Content = _gallery;
    }

    /// <summary>
    /// A gallery tile used: generators make a clip (at <paramref name="at"/> on <paramref name="track"/>, else at the
    /// playhead); effects and looks go on <paramref name="target"/>, else on the selected video clips.
    /// </summary>
    private void UsePreset(Preset preset, long? at = null, Track? track = null, Clip? target = null)
    {
        if (preset.Kind == PresetKind.Generator)
        {
            long t = FrameRates.SnapToFrame(at ?? _s.Playhead, _s.Fps);
            var into = track is { Kind: TrackKind.Video, Locked: false } ? track
                : preset.Title != null ? TopVideoTrack() : _s.Sequence.VideoTracks.LastOrDefault(x => !x.Locked);
            if (into == null || preset.Create == null) { SetStatus("No unlocked video track", warn: true); return; }
            var trackId = into.Id;
            Clip? created = null;
            _s.Execute($"Insert {preset.Group}: {preset.Name}", p =>
            {
                created = preset.Create();
                created.Start = t;
                EditOps.AddClip(p.ActiveSequence, p.ActiveSequence.FindTrack(trackId)!, created);
            });
            if (created != null) { _s.Select([created]); ShowInspector(); }
            return;
        }
        // Onto a whole track (dropped on its empty space, or the track is selected with no clips): effects become
        // track effects; looks go on every video clip on it.
        var kind = preset.IsAudio ? TrackKind.Audio : TrackKind.Video;
        string what = preset.IsAudio ? "audio" : "video";
        var wholeTrack = track ?? (target == null && !_s.SelectedClips.Any() && _s.SelectedTrackId is Guid st ? _s.Sequence.FindTrack(st) : null);
        if (target == null && wholeTrack is { } tr && tr.Kind == kind)
        {
            var trackId = tr.Id;
            if (preset.EffectType != null)
            {
                _s.Execute($"Track effect: {preset.Group} {preset.Name}", p => preset.Apply?.Invoke(TrackEffects.Host(p.ActiveSequence.FindTrack(trackId)!)));
                _s.SelectTrack(_s.Sequence.FindTrack(trackId));
                ShowInspector();
                SetStatus($"{preset.Group}: {preset.Name} on every clip of {tr.Name}");
                return;
            }
            target = null;
            var all = tr.Clips.Where(c => c.Kind == ClipKind.Media).Select(c => c.Id).ToList();
            if (all.Count == 0) { SetStatus($"{tr.Name} has no {what} clips", warn: true); return; }
            _s.Execute($"{preset.Group}: {preset.Name} on {tr.Name}", p => { foreach (var id in all) if (p.ActiveSequence.FindClip(id) is { } c) preset.Apply?.Invoke(c); });
            SetStatus($"{preset.Group}: {preset.Name} on {all.Count} clips of {tr.Name}");
            return;
        }
        var targets = (target != null ? [target] : _s.SelectedClips.ToList())
            .Where(c => c.Kind == ClipKind.Media && _s.Sequence.FindTrackOf(c)?.Kind == kind).Select(c => c.Id).ToList();
        if (targets.Count == 0) { SetStatus($"Select an {what} clip or an {what} track first (or drag '{preset.Name}' onto one)", warn: true); return; }
        _s.Execute($"{preset.Group}: {preset.Name}", p =>
        {
            foreach (var id in targets) if (p.ActiveSequence.FindClip(id) is { } c) preset.Apply?.Invoke(c);
        });
        if (target != null) _s.Select([target]);
        ShowInspector();
        SetStatus($"{preset.Group}: {preset.Name} on {targets.Count} clip{(targets.Count == 1 ? "" : "s")}");
    }

    private void BuildTransitionsPanel()
    {
        var sp = new StackPanel { Margin = new Thickness(14, 8, 14, 14) };
        sp.Children.Add(new TextBlock { Text = "Dissolve (crossfade)", Style = (Style)FindResource("SectionHeader") });
        sp.Children.Add(new TextBlock { Text = "Drag one clip so it overlaps the previous clip on the same track — the overlap becomes a crossfade (video dissolve, equal-power audio). Drag the overlap wider or narrower to change its duration.", Style = (Style)FindResource("Dim") });
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var sec in new[] { 0.5, 1.0, 2.0 })
        {
            var b = new Button { Content = $"Crossfade {sec:0.#} s at playhead cut", Style = (Style)FindResource("SecondaryButton"), Margin = new Thickness(0, 0, 6, 6) };
            b.Click += (_, _) => CrossfadeAtPlayhead(Flicks.FromSeconds(sec));
            row.Children.Add(b);
        }
        sp.Children.Add(row);
        sp.Children.Add(new TextBlock { Text = "Fade to/from black", Style = (Style)FindResource("SectionHeader") });
        sp.Children.Add(new TextBlock { Text = "Use the fade handles on a clip's top corners (or right-click › Fades).", Style = (Style)FindResource("Dim") });
        sp.Children.Add(new TextBlock { Text = "Planned", Style = (Style)FindResource("SectionHeader") });
        sp.Children.Add(new TextBlock { Text = "Wipes, slides, zoom, glitch transitions and per-transition easing curves arrive with the GPU compositor.", Style = (Style)FindResource("Dim"), Foreground = (System.Windows.Media.Brush)FindResource("TextFaint") });
        TransitionsHost.Content = sp;
    }

    private void CrossfadeAtPlayhead(long length)
    {
        long cut = _s.Playhead;
        bool done = false;
        _s.Execute("Add crossfade", p =>
        {
            foreach (var track in p.ActiveSequence.Tracks.Where(t => !t.Locked))
            {
                // Find the cut nearest to the playhead (within half a second).
                var pairs = track.Clips.SelectMany(a => track.Clips.Where(b => b.Start == a.End).Select(b => (a, b)))
                    .Where(x => Math.Abs(x.a.End - cut) < Flicks.PerSecond / 2).ToList();
                foreach (var (a, b) in pairs)
                {
                    long at = a.End;
                    EditOps.TrimEnd(p, a, at + length / 2);               // extend left clip into the right one (uses handles)
                    EditOps.TrimStart(p, b, at - length / 2);             // extend right clip back over the left one
                    if (a.End <= b.Start) { EditOps.TrimEnd(p, a, at); b.Start -= Math.Min(length, b.Start); }   // no handles: overlap by moving
                    done = true;
                }
            }
        });
        SetStatus(done ? "Crossfade added" : "No cut between two adjacent clips near the playhead", warn: !done);
    }

    // ------------------------------------------------------------------ mixer
    private string _mixerKey = "";

    private void BuildMixer() => RefreshMixer();

    private void RefreshMixer()
    {
        string key = string.Join(",", _s.Sequence.AudioTracks.Select(t => t.Id)) + _s.Project.GetHashCode();
        if (key == _mixerKey && MixerHost.Content != null) { RefreshMixerValues(); return; }
        _mixerKey = key;
        _mixerRefreshers.Clear();
        _levelMeters.Clear();
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10) };
        foreach (var t in _s.Sequence.AudioTracks) row.Children.Add(Strip(t.Id, t.Name, false));
        row.Children.Add(new Border { Width = 1, Background = (System.Windows.Media.Brush)FindResource("Bg4"), Margin = new Thickness(6, 0, 6, 0) });
        row.Children.Add(Strip(Guid.Empty, "Master", true));
        var outer = new DockPanel();
        var note = new TextBlock { Text = "Meters show what you hear while playing: peak and average per track and for the master, plus live loudness. Click a red clip light to reset it. Per-track audio effects and voice-over recording are still to come.", Style = (Style)FindResource("Dim"), FontSize = 11, Margin = new Thickness(12, 0, 12, 10), TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(note, Dock.Bottom);
        outer.Children.Add(note);
        var loud = BuildLoudnessPanel();
        DockPanel.SetDock(loud, Dock.Bottom);
        outer.Children.Add(loud);
        outer.Children.Add(row);
        MixerHost.Content = outer;
    }

    private readonly List<Action> _mixerRefreshers = [];

    // ------------------------------------------------------------------ live meters
    private readonly Dictionary<Guid, Controls.LevelMeter> _levelMeters = [];       // Guid.Empty = master
    private TextBlock? _lufsText;
    private DateTime _lastMeterTick = DateTime.UtcNow;
    private bool _metersMoving;

    /// <summary>The levels being heard right now (the sound card's clock), or null when not playing live.</summary>
    private Playback.MeterBlock? HeardLevels => _live is { } live ? live.Meters.At(live.HeardSample) : null;

    /// <summary>Every screen refresh while playing (and until the meters have fallen back): meters and loudness.</summary>
    private void WireMeters() => System.Windows.Media.CompositionTarget.Rendering += (_, _) =>
    {
        var now = DateTime.UtcNow;
        double dt = Math.Clamp((now - _lastMeterTick).TotalSeconds, 0, 0.1);
        _lastMeterTick = now;
        var b = HeardLevels;
        if (b == null && !_metersMoving) return;
        bool moving = false;
        foreach (var (id, meter) in _levelMeters)
        {
            float pl = 0, pr = 0, rl = 0, rr = 0;
            if (b != null)
            {
                if (id == Guid.Empty) { pl = b.MasterPeakL; pr = b.MasterPeakR; rl = b.MasterRmsL; rr = b.MasterRmsR; }
                else if (b.IndexOf(id) is int i and >= 0) { pl = b.Peak[i * 2]; pr = b.Peak[i * 2 + 1]; rl = b.Rms[i * 2]; rr = b.Rms[i * 2 + 1]; }
            }
            moving |= meter.Push(pl, pr, rl, rr, dt);
        }
        Timeline.SetTrackLevels(b == null ? null : id => b.IndexOf(id) is int i and >= 0 ? Math.Max(b.Peak[i * 2], b.Peak[i * 2 + 1]) : 0f);
        moving |= b != null;
        _metersMoving = moving;
        if (b != null && _lufsText != null)
        {
            static string L(double v) => double.IsFinite(v) ? v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) : "—";
            _lufsText.Text = $"M {L(b.MomentaryLufs)}  S {L(b.ShortTermLufs)}\nI {L(b.IntegratedLufs)} LUFS";
        }
    };
    private string _lastLoudness = "";
    private CancellationTokenSource? _loudnessCts;

    /// <summary>"Analyze loudness": mixes the timeline exactly like export and measures it (EBU R128).</summary>
    private FrameworkElement BuildLoudnessPanel()
    {
        var box = new Border { Background = (System.Windows.Media.Brush)FindResource("Bg2"), CornerRadius = new CornerRadius(6), Margin = new Thickness(12, 0, 12, 8), Padding = new Thickness(12, 10, 12, 10) };
        var sp = new StackPanel();
        var head = new DockPanel();
        var btn = new Button { Content = "Analyze loudness", Style = (Style)FindResource("SecondaryButton"), ToolTip = "Measures the whole mix (or the loop region) the way export will render it." };
        DockPanel.SetDock(btn, Dock.Right);
        head.Children.Add(btn);
        head.Children.Add(new TextBlock { Text = "Loudness (EBU R128)", FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(head);
        var result = new TextBlock { Style = (Style)FindResource("Dim"), Margin = new Thickness(0, 8, 0, 0), FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), FontSize = 11.5, Text = _lastLoudness.Length > 0 ? _lastLoudness : "Not measured yet." };
        sp.Children.Add(result);
        box.Child = sp;
        btn.Click += async (_, _) =>
        {
            if (_s.Tools == null || _s.Sequence.Duration <= 0) { result.Text = "Nothing to measure."; return; }
            if (_loudnessCts != null) { _loudnessCts.Cancel(); return; }
            var (a, b) = _s.ExportRangeLoopOrAll();
            var snap = BadCut.Core.Serialization.ProjectJson.DeepClone(_s.Project);
            foreach (var m in snap.Media) m.IsMissing = _s.Project.FindMedia(m.Id)?.IsMissing ?? false;
            _loudnessCts = new CancellationTokenSource();
            btn.Content = "Cancel";
            try
            {
                var progress = new Progress<double>(f => result.Text = $"Measuring… {f:P0}");
                var r = await LoudnessAnalysis.AnalyzeTimelineAsync(_s.Tools, snap, snap.ActiveSequence, a, b, progress, _loudnessCts.Token);
                string scope = _s.Sequence.LoopEnd > _s.Sequence.LoopStart ? "loop region" : "whole timeline";
                var lines = new List<string>
                {
                    r.IsSilent ? "Silent." : $"Integrated   {r.IntegratedLufs,6:0.0} LUFS   ({scope})",
                    $"True peak    {r.TruePeakDbtp,6:0.0} dBTP" + (r.TruePeakDbtp > -1 ? "   ⚠ above -1 dBTP" : ""),
                    $"Range (LRA)  {r.LoudnessRangeLu,6:0.0} LU",
                    $"Max short    {r.MaxShortTermLufs,6:0.0} LUFS",
                };
                if (!r.IsSilent)
                    foreach (var t in LoudnessTarget.Common.Take(3))
                    {
                        var (g, limited) = LoudnessAnalysis.NormalizationGain(r, t);
                        lines.Add($"→ {t.Lufs,4:0} LUFS needs {g:+0.0;-0.0} dB{(limited ? " (peak-limited)" : "")}");
                    }
                _lastLoudness = string.Join("\n", lines);
                result.Text = _lastLoudness;
            }
            catch (OperationCanceledException) { result.Text = "Cancelled."; }
            catch (Exception ex) { result.Text = "Failed: " + ex.Message; App.Log("LOUDNESS", ex.ToString()); }
            finally { _loudnessCts = null; btn.Content = "Analyze loudness"; }
        };
        return box;
    }

    private void RefreshMixerValues()
    {
        foreach (var r in _mixerRefreshers) r();
    }

    private FrameworkElement Strip(Guid trackId, string name, bool master)
    {
        var sp = new StackPanel { Width = 84, Margin = new Thickness(4, 0, 4, 0) };
        sp.Children.Add(new TextBlock { Text = name, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        double Get() => master ? _s.Sequence.MasterVolumeDb : _s.Sequence.FindTrack(trackId)?.VolumeDb ?? 0;
        void Set(Project p, double v) { if (master) p.ActiveSequence.MasterVolumeDb = v; else p.ActiveSequence.FindTrack(trackId)!.VolumeDb = v; }
        var db = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), FontSize = 11 };
        var fader = new Slider { Orientation = Orientation.Vertical, Minimum = -60, Maximum = 12, Height = 150, HorizontalAlignment = HorizontalAlignment.Center, ToolTip = "Volume (dB). Double-click resets to 0 dB." };
        bool editing = false, updating = false;
        fader.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2) { _s.Execute("Reset volume", p => Set(p, 0)); e.Handled = true; return; }
            if (!_s.History.InTransaction) { editing = true; _s.History.Begin(master ? "Master volume" : "Track volume"); }
        };
        fader.PreviewMouseLeftButtonUp += (_, _) => { if (editing) { editing = false; _s.History.Commit(); } };
        fader.ValueChanged += (_, e) =>
        {
            if (updating) return;
            double v = Math.Round(e.NewValue, 1);
            if (editing) { Set(_s.Project, v); _s.History.NotifyLiveChange(); }
            else _s.Execute("Volume", p => Set(p, v));
            db.Text = $"{v:+0.0;-0.0;0.0} dB";
        };
        // Fader and meter side by side (the master's meter has a dB scale).
        var meter = new Controls.LevelMeter(scale: master) { Height = 150, Margin = new Thickness(6, 0, 0, 0) };
        _levelMeters[master ? Guid.Empty : trackId] = meter;
        var faderRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        faderRow.Children.Add(fader);
        faderRow.Children.Add(meter);
        sp.Children.Add(faderRow);
        sp.Children.Add(db);
        if (master)
        {
            sp.Width = 110;
            _lufsText = new TextBlock { Text = "M —  S —\nI — LUFS", HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
                FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont"), FontSize = 11, Margin = new Thickness(0, 6, 0, 0),
                ToolTip = "Loudness of what's playing (EBU R128): M = momentary (last 0.4 s), S = short-term (last 3 s), I = integrated since you pressed play. Shorts/YouTube aim near −14 LUFS." };
            _lufsText.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
            sp.Children.Add(_lufsText);
        }
        if (!master)
        {
            var pan = new Slider { Minimum = -1, Maximum = 1, Margin = new Thickness(0, 6, 0, 0), ToolTip = "Pan" };
            bool panUpdating = false;
            pan.ValueChanged += (_, e) => { if (!panUpdating) _s.Execute("Pan", p => p.ActiveSequence.FindTrack(trackId)!.Pan = Math.Round(e.NewValue, 2)); };
            sp.Children.Add(pan);
            var ms = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            var m = new System.Windows.Controls.Primitives.ToggleButton { Content = "M", Width = 28, ToolTip = "Mute" };
            var s = new System.Windows.Controls.Primitives.ToggleButton { Content = "S", Width = 28, ToolTip = "Solo", Margin = new Thickness(4, 0, 0, 0) };
            m.Click += (_, _) => _s.Execute("Mute", p => p.ActiveSequence.FindTrack(trackId)!.Muted = m.IsChecked == true);
            s.Click += (_, _) => _s.Execute("Solo", p => p.ActiveSequence.FindTrack(trackId)!.Solo = s.IsChecked == true);
            ms.Children.Add(m);
            ms.Children.Add(s);
            sp.Children.Add(ms);
            _mixerRefreshers.Add(() =>
            {
                var t = _s.Sequence.FindTrack(trackId);
                if (t == null) return;
                panUpdating = true; pan.Value = t.Pan; panUpdating = false;
                m.IsChecked = t.Muted; s.IsChecked = t.Solo;
            });
        }
        void Update() { if (editing) return; updating = true; fader.Value = Get(); db.Text = $"{Get():+0.0;-0.0;0.0} dB"; updating = false; }
        Update();
        _mixerRefreshers.Add(Update);
        return sp;
    }

    // ------------------------------------------------------------------ export
    private void ShowExportDialog()
    {
        if (_s.Tools == null || _queue == null) return;
        if (_s.Sequence.Duration <= 0) { MessageBox.Show(this, "The timeline is empty — nothing to export yet.", "Export", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var jobs = ExportDialog.Show(this, _s, _settings);
        if (jobs == null) return;
        foreach (var j in jobs) _queue.Enqueue(j);
        SetStatus(jobs.Count == 1 ? "Export queued" : $"{jobs.Count} exports queued");
    }

    private RenderWindow? _renderWindow;

    /// <summary>The render window, created on demand (closing it only hides the numbers; the render goes on).</summary>
    private RenderWindow RenderWin(RenderQueue q)
    {
        if (_renderWindow != null) return _renderWindow;
        var w = _renderWindow = new RenderWindow(this, _settings.ShowRenderPicture, q.CancelCurrent);
        w.ShowPictureChanged += on => _settings.ShowRenderPicture = on;
        w.Closed += (_, _) => _renderWindow = null;
        if (q.Current is { } job) w.Begin(job, q.PendingCount);
        return w;
    }

    private void WireRenderQueue(RenderQueue q)
    {
        RenderCancel.Click += (_, _) => q.CancelCurrent();
        RenderStatusText.Cursor = System.Windows.Input.Cursors.Hand;
        RenderStatusText.ToolTip = "Show the render window";
        RenderStatusText.MouseLeftButtonUp += (_, _) => { if (q.Current != null) { var w = RenderWin(q); w.Show(); w.Activate(); } };
        q.Started += job => Dispatcher.BeginInvoke(() =>
        {
            RenderStatus.Visibility = Visibility.Visible;
            RenderStatusText.Text = $"Rendering {Path.GetFileName(job.OutputPath)}" + (q.PendingCount > 0 ? $" (+{q.PendingCount} queued)" : "");
            RenderProgress.Value = 0;
            _lastRenderPicture = DateTime.MinValue;
            var w = RenderWin(q);
            w.Begin(job, q.PendingCount);
            if (!w.IsVisible) w.Show();
        });
        q.Progress += (job, p) => Dispatcher.BeginInvoke(() =>
        {
            RenderProgress.Value = p.Fraction;
            string left = p.Stats?.Remaining is { } r ? $", {(r.TotalHours >= 1 ? r.ToString(@"h\:mm\:ss") : r.ToString(@"m\:ss"))} left" : "";
            RenderStatusText.Text = $"{p.Stage} {Path.GetFileName(job.OutputPath)} {p.Fraction:P0}" + (p.Speed > 0 ? $" ({p.Speed:0.0}×{left})" : "");
            if (_renderWindow is { IsVisible: true } w)
            {
                w.Report(p);
                if (w.ShowPicture && p.Stats != null) UpdateRenderPicture(job, p.Stats, w);
            }
        });
        q.Completed += (job, r) => Dispatcher.BeginInvoke(() =>
        {
            if (q.PendingCount == 0) RenderStatus.Visibility = Visibility.Collapsed;
            if (_renderWindow is { IsVisible: true } rw)
            {
                // The window shows the outcome; no extra message boxes.
                rw.Finish(r);
                if (r.Success) SetStatus($"Exported {Path.GetFileName(r.OutputPath)} in {r.Elapsed:mm\\:ss} — {r.EncoderDescription}");
                else SetStatus(r.Cancelled ? "Export cancelled — no partial file was left behind" : "Export failed", warn: !r.Cancelled);
                return;
            }
            if (r.Cancelled) { SetStatus("Export cancelled — no partial file was left behind"); return; }
            if (!r.Success)
            {
                SetStatus("Export failed", warn: true);
                TextViewer.Show(this, "Export failed", $"{r.Error}\n\nFull log:\n{r.LogPath}");
                return;
            }
            SetStatus($"Exported {Path.GetFileName(r.OutputPath)} in {r.Elapsed:mm\\:ss} — {r.EncoderDescription}");
            var allNotes = r.Notes.Concat(r.Warnings).ToList();
            string warn = allNotes.Count > 0 ? "\n\nNotes:\n• " + string.Join("\n• ", allNotes) : "";
            if (MessageBox.Show(this, $"Export finished!\n\n{r.OutputPath}\nEncoder: {r.EncoderDescription}\nDuration: {r.MeasuredDurationSeconds:0.000} s (timeline {r.ExpectedDurationSeconds:0.000} s){warn}\n\nShow in Explorer?",
                    "Export complete", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                Process.Start("explorer.exe", $"/select,\"{r.OutputPath}\"");
        });
    }

    private async void ExportFrame()
    {
        if (_s.Tools == null) return;
        var dlg = new SaveFileDialog { Filter = "PNG image|*.png", FileName = $"{_s.Project.Name}_{Timecode.Format(_s.Playhead, _s.Fps).Replace(':', '-')}.png" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var snap = BadCut.Core.Serialization.ProjectJson.DeepClone(_s.Project);
            foreach (var m in snap.Media) m.IsMissing = _s.Project.FindMedia(m.Id)?.IsMissing ?? false;
            var png = await FrameRenderer.RenderPngAsync(_s.Tools, snap, snap.ActiveSequence, _s.Playhead, snap.Settings.Width, snap.Settings.Height, CancellationToken.None);
            if (png == null) throw new InvalidOperationException("The frame could not be rendered (see log).");
            await File.WriteAllBytesAsync(dlg.FileName, png);
            SetStatus($"Saved frame {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Export frame", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ShowDiagnostics()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"BadCUT {App.Version} · .NET {Environment.Version} · {Environment.OSVersion} · {Environment.ProcessorCount} logical CPUs");
        sb.AppendLine($"FFmpeg: {(_s.Tools == null ? "NOT FOUND" : _s.Tools.FfmpegPath)}");
        sb.AppendLine($"Cache: {_s.Cache.Root} ({_s.Cache.SizeBytes() / 1048576.0:0} MB, limit {_settings.CacheLimitMB} MB)");
        sb.AppendLine($"Autosave: {_s.Recovery.Folder}");
        sb.AppendLine($"Logs: {App.LogDir}");
        sb.AppendLine();
        sb.AppendLine("ACCELERATION STATUS (actual, not hoped-for)");
        sb.AppendLine("  Decode:      CPU via the FFmpeg CLI for preview and export");
        sb.AppendLine(Decode.NativeFfmpeg.TryInitialize()
            ? $"               native in-process decoder ready (M2 step 1): {Decode.NativeFfmpeg.Status}; not driving the preview yet (step 4)"
            : $"               native in-process decoder unavailable: {Decode.NativeFfmpeg.Status}");
        sb.AppendLine("               hardware decode (D3D11VA/NVDEC) is M2 step 6");
        sb.AppendLine("  Compositing: GPU (D3D11) for preview and playback; FFmpeg filter graph for export and as the fallback");
        using (var gpu = Gpu.GpuDevice.TryCreate(out var gpuWhy))
            sb.AppendLine(gpu != null
                ? $"               D3D11 compositor ready on {gpu.Description}; titles drawn once by the exporter's drawtext, then composited on the GPU"
                : $"               D3D11 compositor unavailable: {gpuWhy}");
        sb.AppendLine($"  Preview:     {_preview.GpuStatus} while paused/scrubbing");
        sb.AppendLine($"  Playback:    {(_preview.Gpu != null ? "live: sound card clock + GPU frames" : "prerendered proxy (" + _preview.GpuStatus + ")")}");
        if (_s.Tools != null)
        {
            var caps = await EncoderCapabilities.DetectAsync(_s.Tools);
            sb.AppendLine("  Encode (tested by actually encoding a few frames):");
            foreach (var c in caps)
                sb.AppendLine($"    {(c.Available ? "✓" : "✗")} {c.Encoder.FfmpegName,-12} {c.Encoder.Vendor,-18} {c.Reason}");
            sb.AppendLine($"  FFmpeg major version: {await ExportRunner.GetMajorVersionAsync(_s.Tools, CancellationToken.None)}");
        }
        TextViewer.Show(this, "Diagnostics", sb.ToString());
    }
}

public partial class MainWindow
{
    private DateTime _lastRenderPicture = DateTime.MinValue;
    private bool _renderPictureBusy;
    private System.Windows.Media.Imaging.WriteableBitmap? _renderBitmap;

    /// <summary>
    /// The render window's live picture: the frame FFmpeg is at, drawn by the GPU compositor from the job's own
    /// snapshot (the same picture the export makes, within ~1 level). At most ~3 per second and small, so the render
    /// barely notices; skipped while the previous one is still being drawn.
    /// </summary>
    private async void UpdateRenderPicture(Export.ExportJob job, Export.RenderStats s, RenderWindow w)
    {
        if (!job.Profile.HasVideo || _renderPictureBusy || (DateTime.Now - _lastRenderPicture).TotalMilliseconds < 330) return;
        if (_preview.Gpu is not { } gpu) { w.SetPicture(null, "The live picture needs the GPU preview: " + _preview.GpuStatus); return; }
        _renderPictureBusy = true;
        _lastRenderPicture = DateTime.Now;
        try
        {
            var settings = job.Snapshot.Settings;
            double aspect = (job.Profile.Width > 0 && job.Profile.Height > 0 ? job.Profile.Width / (double)job.Profile.Height : settings.Width / (double)settings.Height);
            int h = 270, wpx = Math.Max(2, (int)(h * aspect) / 2 * 2);
            if (wpx > 480) { wpx = 480; h = Math.Max(2, (int)(wpx / aspect) / 2 * 2); }
            long t = job.RangeStart + Core.Time.Flicks.FromSeconds(s.OutSeconds);
            t = Math.Min(Core.Time.FrameRates.SnapToFrame(t, settings.FrameRate), Math.Max(job.RangeStart, job.RangeEnd - job.Snapshot.FrameDuration));
            var frame = await gpu.RenderAsync(job.Snapshot, job.SequenceId, t, wpx, h);
            if (frame == null || _renderWindow != w) return;                 // superseded by the main preview, or window gone
            if (_renderBitmap == null || _renderBitmap.PixelWidth != frame.Width || _renderBitmap.PixelHeight != frame.Height)
                _renderBitmap = new System.Windows.Media.Imaging.WriteableBitmap(frame.Width, frame.Height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            _renderBitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
            w.SetPicture(_renderBitmap);
        }
        catch (Exception ex) { App.Log("RENDER", "live picture: " + ex.Message); }
        finally { _renderPictureBusy = false; }
    }
}
