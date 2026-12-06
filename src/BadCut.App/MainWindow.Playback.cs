using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using BadCut.Core.Time;

namespace BadCut.App;

public partial class MainWindow
{
    private bool _playing;
    private Playback.AudioPlayback? _live;          // live playback (step 5): audio clock + GPU frames
    private long _liveRevision;
    private bool _playbackDriving;     // true while the playback clock (not the user) moves the playhead
    private bool _loopPlayback;
    private long _playStartPosition;
    private Button _playButton = null!;

    private void BuildTransport()
    {
        Button B(string glyph, string cmd, double size = 14)
        {
            var b = IconButton(glyph, cmd);
            ((TextBlock)b.Content).FontSize = size;
            b.Margin = new Thickness(2, 0, 2, 0);
            TransportPanel.Children.Add(b);
            return b;
        }
        B("\uE892", "play.start");
        B("\uE76B", "play.prevframe", 12);
        _playButton = B("\uE768", "play.toggle", 18);
        _playButton.Width = 40;
        B("\uE76C", "play.nextframe", 12);
        B("\uE893", "play.end");
        _loopToggle = new ToggleButton { Content = new TextBlock { Text = "\uE8EE", Style = (Style)FindResource("Icon") }, ToolTip = "Loop playback within the loop region (Q)", Margin = new Thickness(10, 0, 0, 0), Width = 34, Height = 30, Padding = new Thickness(0) };
        _loopToggle.Click += (_, _) => { _loopPlayback = _loopToggle.IsChecked == true; };
        TransportPanel.Children.Add(_loopToggle);

        QualityCombo.ItemsSource = new[] { "Full", "Half", "Quarter" };
        QualityCombo.SelectedIndex = _preview.QualityDivisor switch { 1 => 0, 4 => 2, _ => 1 };
        QualityCombo.SelectionChanged += (_, _) => SetQuality(QualityCombo.SelectedIndex switch { 0 => 1, 2 => 4, _ => 2 });
        VolumeSlider.ValueChanged += (_, _) => PreviewMedia.Volume = VolumeSlider.Value;
        FullscreenButton.Click += (_, _) => ShowFullscreenPreview();
        PopoutButton.Click += (_, _) => TogglePreviewPopout();
        SnapshotButton.Click += (_, _) => _commands.Run("file.exportframe");
        PreviewProgressCancel.Click += (_, _) => { _preview.CancelPrerender(); _wantPlayAfterPrerender = false; _captionsCts?.Cancel(); };
    }

    private Controls.TransformOverlay? _transformOverlay;
    private Controls.ScopesPanel _scopes = null!;

    private void WirePlayback()
    {
        // Move / scale / stretch / rotate handles on the preview (hidden while playing).
        _transformOverlay = new Controls.TransformOverlay(_s, () => _playing || PreviewMedia.Visibility == Visibility.Visible);
        PreviewHost.Children.Insert(PreviewHost.Children.IndexOf(PreviewMedia) + 1, _transformOverlay);
        // Mask handles (Inspector › Masks › Edit on preview), above the clip handles.
        PreviewHost.Children.Insert(PreviewHost.Children.IndexOf(_transformOverlay) + 1,
            new Controls.MaskOverlay(_s, () => _playing || PreviewMedia.Visibility == Visibility.Visible));
        _preview.FrameReady += (bmp, error) =>
        {
            if (_playing && _live == null) return;     // prerender playback shows its own video
            PreviewImage.Source = bmp;
            _scopes.Feed(bmp);
            PreviewMessage.Text = bmp == null && error.Length > 0 ? error : _s.Sequence.AllClips.Any() ? "" : "Import media and drag it to the timeline to start editing.";
            string res = _preview.QualityDivisor == 1 ? "full" : _preview.QualityDivisor == 2 ? "half" : "quarter";
            PreviewBadgeText.Text = _live != null
                ? $"Live playback · GPU video · clock: {_live.DeviceDescription} · {res} res"
                : $"{(_preview.LastFrameSource.Length > 0 ? _preview.LastFrameSource : "Preview")} · exact frame · {res} res";
        };
        PreviewMedia.MediaEnded += (_, _) =>
        {
            if (_loopPlayback && _s.Sequence.LoopStart is long a) { PreviewMedia.Position = ToSpan(a); return; }
            StopPlayback();
        };
        PreviewMedia.MediaFailed += (_, e) =>
        {
            App.Log("PLAYBACK", e.ErrorException?.ToString() ?? "unknown");
            StopPlayback();
            SetStatus("Playback failed: " + e.ErrorException?.Message, warn: true);
        };
        CompositionTarget.Rendering += OnRenderingTick;
    }

    private static TimeSpan ToSpan(long flicks) => TimeSpan.FromTicks((long)(flicks / (double)Flicks.PerSecond * TimeSpan.TicksPerSecond));
    private static long FromSpan(TimeSpan t) => Flicks.FromSeconds(t.TotalSeconds);

    private bool _wantPlayAfterPrerender;

    private void TogglePlayback()
    {
        if (_playing) { StopPlayback(); return; }
        if (_preview.IsPrerendering) { _wantPlayAfterPrerender = !_wantPlayAfterPrerender; return; }
        if (_s.Sequence.Duration <= 0) { SetStatus("Nothing to play yet"); return; }
        // Vegas: with Loop on, play the time selection: from its start when the cursor is outside it.
        if (_loopPlayback && _s.Sequence.LoopStart is long ls && _s.Sequence.LoopEnd is long le && le > ls && (_s.Playhead < ls || _s.Playhead >= le))
            _s.Playhead = ls;
        if (TryStartLivePlayback(out string why)) return;
        if (why.Length > 0) SetStatus("Prerendered playback: " + why);
        if (_preview.PrerenderValid) StartPlayback();
        else _ = EnsurePrerenderAsync(playAfter: true);
    }

    private async Task EnsurePrerenderAsync(bool playAfter)
    {
        if (_s.Tools == null || _preview.IsPrerendering) return;
        _wantPlayAfterPrerender = playAfter;
        PreviewProgress.Visibility = Visibility.Visible;
        PreviewProgressBar.Value = 0;
        PreviewProgressText.Text = "Preparing playback (prerendering a fast preview)…";
        bool ok = await _preview.PrerenderAsync(new Progress<double>(f =>
        {
            PreviewProgressBar.Value = f;
            PreviewProgressText.Text = $"Preparing playback… {f:P0}";
        }));
        PreviewProgress.Visibility = Visibility.Collapsed;
        if (!ok) { SetStatus("Preview prerender failed or was cancelled (see log)", warn: true); return; }
        SetStatus("Playback preview ready");
        if (_wantPlayAfterPrerender) StartPlayback();
    }

    /// <summary>
    /// Real-time playback: the sound card's clock drives the playhead, the GPU draws the frames. Needs the GPU preview;
    /// otherwise <paramref name="why"/> says why and the prerender path is used.
    /// </summary>
    private bool TryStartLivePlayback(out string why)
    {
        why = "";
        if (_preview.Gpu == null) { why = _preview.GpuStatus; return false; }
        _preview.PrewarmTitles();
        if (_s.Playhead >= _s.Sequence.Duration - _s.FrameDuration) _s.Playhead = _loopPlayback && _s.Sequence.LoopStart is long ls ? ls : 0;
        _playStartPosition = _s.Playhead;
        if (!StartLiveAt(_s.Playhead, out why)) return false;
        _playing = true; _transformOverlay?.InvalidateVisual();
        _preview.ResetLiveStats();
        ((TextBlock)_playButton.Content).Text = "\uE769";                     // pause
        PreviewMessage.Text = "";
        if (_live!.NotExact.Count > 0) SetStatus("Live playback approximates: " + string.Join("; ", _live.NotExact), warn: true);
        return true;
    }

    private bool StartLiveAt(long t, out string why)
    {
        _live?.Dispose();
        _live = Playback.AudioPlayback.TryStart(_preview.LiveSnapshot(), _s.Sequence.Id, t, out why);
        _liveRevision = _s.History.Revision;
        if (_live == null) { App.Log("PLAYBACK", why); return false; }
        _preview.PrefetchAround(t);
        return true;
    }

    private void StartPlayback()
    {
        if (_preview.PrerenderPath == null) return;
        _playStartPosition = _s.Playhead;
        if (_s.Playhead >= _s.Sequence.Duration - _s.FrameDuration) _s.Playhead = _loopPlayback && _s.Sequence.LoopStart is long ls ? ls : 0;
        var uri = new Uri(_preview.PrerenderPath);
        if (PreviewMedia.Source != uri) PreviewMedia.Source = uri;
        PreviewMedia.Volume = VolumeSlider.Value;
        PreviewMedia.Position = ToSpan(_s.Playhead - _preview.PrerenderStart);
        PreviewMedia.Visibility = Visibility.Visible;
        PreviewImage.Visibility = Visibility.Hidden;
        PreviewMedia.Play();
        _playing = true; _transformOverlay?.InvalidateVisual();
        ((TextBlock)_playButton.Content).Text = "\uE769";
        PreviewBadgeText.Text = "Interim playback · prerendered preview (stale after edits)";
        PreviewMessage.Text = "";
    }

    private void StopPlayback()
    {
        if (!_playing) return;
        _playing = false;
        _transformOverlay?.InvalidateVisual();
        if (_live != null)
        {
            App.Log("PLAYBACK", $"live playback on {_live.DeviceDescription}: {_preview.Live}; {_live.Underruns} audio underruns");
            _live.Dispose();
            _live = null;
            ((TextBlock)_playButton.Content).Text = "\uE768";                 // play
            _preview.RequestFrame();
            return;
        }
        PreviewMedia.Pause();
        PreviewMedia.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Visible;
        ((TextBlock)_playButton.Content).Text = "\uE768";
        _preview.RequestFrame();
    }

    private void StopAndReturn()
    {
        bool was = _playing;
        StopPlayback();
        if (was) _s.Playhead = _playStartPosition;
    }

    /// <summary>While playing, the media clock drives the playhead (the audio-led clock of the prerender).</summary>
    private void OnRenderingTick(object? sender, EventArgs e)
    {
        if (!_playing) return;
        if (_live != null) { LiveTick(); return; }
        if (!_preview.PrerenderValid)
        {
            // An edit happened during playback: the prerender no longer matches the timeline.
            StopPlayback();
            SetStatus("Timeline changed — press Space to prerender and play again");
            return;
        }
        long t = FromSpan(PreviewMedia.Position) + _preview.PrerenderStart;
        if (_loopPlayback && _s.Sequence.LoopStart is long a && _s.Sequence.LoopEnd is long b && b > a && t >= b)
        {
            PreviewMedia.Position = ToSpan(a - _preview.PrerenderStart);
            t = a;
        }
        _playbackDriving = true;
        _s.Playhead = t;
        _playbackDriving = false;
        Timeline.EnsureVisible(t);
    }

    /// <summary>One screen refresh of live playback: audio clock → playhead → GPU frame, plus look-ahead.</summary>
    private void LiveTick()
    {
        // An edit during playback: restart from here so it's heard and seen at once.
        if (_s.History.Revision != _liveRevision && !StartLiveAt(_s.Playhead, out _)) { StopPlayback(); return; }
        long t = _live!.Position;
        if (_loopPlayback && _s.Sequence.LoopStart is long a && _s.Sequence.LoopEnd is long b && b > a && t >= b)
        {
            if (!StartLiveAt(a, out _)) { StopPlayback(); return; }
            t = a;
        }
        else if (_live.Ended) { StopPlayback(); return; }
        _playbackDriving = true;
        _s.Playhead = t;
        _playbackDriving = false;
        Timeline.EnsureVisible(t);
        var live = _live;
        _preview.RequestLiveFrame(t, () => live.Position);
        _preview.PrefetchAround(t);
    }

    private void SeekPlayback()
    {
        if (_playing && _live != null) { if (!StartLiveAt(_s.Playhead, out _)) StopPlayback(); return; }
        if (_playing && _preview.PrerenderPath != null) PreviewMedia.Position = ToSpan(_s.Playhead - _preview.PrerenderStart);
    }

    private PreviewOutputWindow? _output;

    /// <summary>
    /// F11: the preview picture full screen on another monitor (the one BadCUT isn't on; the same one if there is only
    /// one). Pressing it again while it's full screen closes it.
    /// </summary>
    private void ShowFullscreenPreview()
    {
        if (_output is { IsFullScreen: true }) { _output.Close(); return; }
        var here = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        var target = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(sc => !sc.DeviceName.Equals(here.DeviceName)) ?? here;
        OutputWindow().ShowFullScreenOn(target.Bounds);
        SetStatus(target.DeviceName != here.DeviceName ? "Preview full screen on the other monitor (Esc or F11 to leave)" : "Preview full screen (Esc or F11 to leave)");
    }

    /// <summary>Shift+F11: the preview in its own window, to move and resize anywhere. Again closes it.</summary>
    private void TogglePreviewPopout()
    {
        if (_output is { IsFullScreen: false }) { _output.Close(); return; }
        OutputWindow().ShowFloating();
        SetStatus("Preview popped out: drag it anywhere, resize it, double-click for full screen");
    }

    private PreviewOutputWindow OutputWindow()
    {
        if (_output != null) return _output;
        _output = new PreviewOutputWindow(this, PreviewImage, PreviewMedia, _settings, e => OnPreviewKeyDown(this, e));
        _output.Closed += (_, _) => _output = null;
        return _output;
    }

    private void WireTimelineScrolling()
    {
        Timeline.ViewChanged += UpdateScrollBars;
        TimelineHScroll.Scroll += (_, _) => Timeline.SetScroll(Flicks.FromSeconds(TimelineHScroll.Value));
        TimelineVScroll.Scroll += (_, _) => Timeline.SetScroll(Timeline.ScrollTime, TimelineVScroll.Value);
    }

    private bool _updatingScroll;

    private void UpdateScrollBars()
    {
        if (_updatingScroll) return;
        _updatingScroll = true;
        double visible = Flicks.ToSeconds(Timeline.VisibleDuration);
        double total = Math.Max(Flicks.ToSeconds(_s.Sequence.Duration) + visible * 0.5, visible);
        TimelineHScroll.Minimum = 0;
        TimelineHScroll.Maximum = Math.Max(0, total - visible);
        TimelineHScroll.ViewportSize = visible;
        TimelineHScroll.LargeChange = visible * 0.8;
        TimelineHScroll.Value = Flicks.ToSeconds(Timeline.ScrollTime);
        double viewH = Math.Max(1, Timeline.ActualHeight - Controls.TimelineView.RulerHeight);
        TimelineVScroll.Minimum = 0;
        TimelineVScroll.Maximum = Math.Max(0, Timeline.ContentHeight - viewH);
        TimelineVScroll.ViewportSize = viewH;
        TimelineVScroll.Value = Timeline.ScrollY;
        _updatingScroll = false;
    }
}
