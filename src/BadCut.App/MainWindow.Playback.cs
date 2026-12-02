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
        B("", "play.start");
        B("", "play.prevframe", 12);
        _playButton = B("", "play.toggle", 18);
        _playButton.Width = 40;
        B("", "play.nextframe", 12);
        B("", "play.end");
        _loopToggle = new ToggleButton { Content = new TextBlock { Text = "", Style = (Style)FindResource("Icon") }, ToolTip = "Loop playback within the loop region (Q)", Margin = new Thickness(10, 0, 0, 0), Width = 34, Height = 30, Padding = new Thickness(0) };
        _loopToggle.Click += (_, _) => { _loopPlayback = _loopToggle.IsChecked == true; };
        TransportPanel.Children.Add(_loopToggle);

        QualityCombo.ItemsSource = new[] { "Full", "Half", "Quarter" };
        QualityCombo.SelectedIndex = _preview.QualityDivisor switch { 1 => 0, 4 => 2, _ => 1 };
        QualityCombo.SelectionChanged += (_, _) => SetQuality(QualityCombo.SelectedIndex switch { 0 => 1, 2 => 4, _ => 2 });
        VolumeSlider.ValueChanged += (_, _) => PreviewMedia.Volume = VolumeSlider.Value;
        FullscreenButton.Click += (_, _) => ShowFullscreenPreview();
        SnapshotButton.Click += (_, _) => _commands.Run("file.exportframe");
        PreviewProgressCancel.Click += (_, _) => { _preview.CancelPrerender(); _wantPlayAfterPrerender = false; };
    }

    private void WirePlayback()
    {
        _preview.FrameReady += (bmp, error) =>
        {
            if (_playing) return;
            PreviewImage.Source = bmp;
            PreviewMessage.Text = bmp == null && error.Length > 0 ? error : _s.Sequence.AllClips.Any() ? "" : "Import media and drag it to the timeline to start editing.";
            PreviewBadgeText.Text = $"{(_preview.LastFrameSource.Length > 0 ? _preview.LastFrameSource : "Preview")} · exact frame · {(_preview.QualityDivisor == 1 ? "full" : _preview.QualityDivisor == 2 ? "half" : "quarter")} res";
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
        _playing = true;
        ((TextBlock)_playButton.Content).Text = "";
        PreviewBadgeText.Text = "Interim playback · prerendered preview (stale after edits)";
        PreviewMessage.Text = "";
    }

    private void StopPlayback()
    {
        if (!_playing) return;
        _playing = false;
        PreviewMedia.Pause();
        PreviewMedia.Visibility = Visibility.Collapsed;
        PreviewImage.Visibility = Visibility.Visible;
        ((TextBlock)_playButton.Content).Text = "";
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

    private void SeekPlayback()
    {
        if (_playing && _preview.PrerenderPath != null) PreviewMedia.Position = ToSpan(_s.Playhead - _preview.PrerenderStart);
    }

    private void ShowFullscreenPreview()
    {
        // Mirrors the preview host (frame or playback) onto a borderless window. Esc / F11 closes it.
        var screens = System.Windows.Forms.Screen.AllScreens;
        var target = screens.FirstOrDefault(sc => !sc.Primary) ?? screens[0];
        // Screen bounds are physical pixels; WPF positions in DIPs.
        var dpi = VisualTreeHelper.GetDpi(this);
        var win = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Background = Brushes.Black, ShowInTaskbar = false, Owner = this,
            Left = target.Bounds.Left / dpi.DpiScaleX, Top = target.Bounds.Top / dpi.DpiScaleY,
            Width = target.Bounds.Width / dpi.DpiScaleX, Height = target.Bounds.Height / dpi.DpiScaleY,
            Content = new Rectangle { Fill = new VisualBrush(PreviewHost) { Stretch = Stretch.Uniform } },
        };
        win.KeyDown += (_, e) =>
        {
            if (e.Key is System.Windows.Input.Key.Escape or System.Windows.Input.Key.F11) win.Close();
            else if (e.Key == System.Windows.Input.Key.Space) TogglePlayback();
        };
        win.Loaded += (_, _) => win.WindowState = WindowState.Maximized;
        win.Show();
        SetStatus(screens.Length > 1 ? "Full-screen preview on secondary monitor (Esc to close)" : "Full-screen preview (Esc to close)");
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
