using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using BadCut.App.Controls;
using BadCut.App.Services;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Media;

namespace BadCut.App;

/// <summary>
/// Main editor window. Split into partial files by concern:
///   MainWindow.Commands.cs  — command registry, menus, toolbar, keyboard
///   MainWindow.Files.cs     — new/open/save, autosave, recovery, relink, collect
///   MainWindow.Media.cs     — import, bins, drag &amp; drop, placing media
///   MainWindow.Playback.cs  — preview frames, prerender playback, transport
///   MainWindow.Panels.cs    — effects / transitions / mixer panels, export, dialogs
/// </summary>
public partial class MainWindow : Window
{
    private readonly AppSettings _settings;
    private readonly EditorSession _s;
    private readonly AssetService _assets;
    private readonly PreviewController _preview;
    private readonly TrimmerController _trimmer;
    private readonly CommandRegistry _commands = new();
    private readonly DispatcherTimer _autosaveTimer = new();
    private RenderQueue? _queue;
    private PlayheadLayer _playheadLayer = null!;

    public MainWindow()
    {
        InitializeComponent();
        VersionText.Text = $"BadCUT v{App.Version}";
        _settings = AppSettings.Load();
        BadCut.Playback.WhisperInstaller.ChosenFolder = _settings.SpeechEngineFolder;
        _s = new EditorSession(_settings);
        _assets = new AssetService(_s, Dispatcher);
        _preview = new PreviewController(_s) { QualityDivisor = _settings.PreviewQuality };
        _trimmer = new TrimmerController(_s);

        LeftCol.Width = new GridLength(_settings.LeftPanelWidth);
        RightCol.Width = new GridLength(_settings.RightPanelWidth);
        TimelineRow.Height = new GridLength(_settings.TimelineHeight);

        // Window chrome buttons
        MinButton.Click += (_, _) => WindowState = WindowState.Minimized;
        MaxButton.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        CloseButton.Click += (_, _) => Close();
        // Maximized windows overhang the screen; pad by the measured overhang (MainWindow.Maximize.cs).
        HookMaximizedPadding();
        StateChanged += (_, _) =>
        {
            MaxIcon.Text = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        };

        Timeline.Attach(_s, _assets);
        _playheadLayer = new PlayheadLayer(Timeline, _s);
        PlayheadHost.Children.Add(_playheadLayer);
        PlayheadHost.Children.Add(new TrackLevelsLayer(Timeline));
        Inspector.Attach(_s, _assets);
        Inspector.PanCropRequested += OpenPanCrop;

        BuildCommands();
        BuildMenus();
        BuildToolbar();
        BuildTransport();
        BuildTimelineTools();
        BuildMediaPanel();
        BuildEffectsPanel();
        BuildTransitionsPanel();
        BuildMixer();
        WireMeters();
        _scopes = new Controls.ScopesPanel(_settings);
        ((System.Windows.Controls.TabItem)RightTabs.Items[2]).Content = _scopes;          // the Scopes tab
        WirePlayback();
        WireTrimmer();
        WireDocking();
        WireTimelineScrolling();

        _s.ProjectChanged += OnProjectChanged;
        _s.TogglesChanged += UpdateToggleButtons;
        _s.PlayheadChanged += OnPlayheadChanged;
        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
        Closed += (_, _) => { _live?.Dispose(); _trimmer.Dispose(); _preview.Dispose(); _s.Recovery.Dispose(); };   // stop audio, the GPU render thread, decode workers

        if (_s.Tools != null)
        {
            _queue = new RenderQueue(_s.Tools);
            WireRenderQueue(_queue);
        }

        _autosaveTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, _settings.AutosaveMinutes));
        _autosaveTimer.Tick += async (_, _) => await AutosaveAsync();
        _autosaveTimer.Start();

        OnProjectChanged();
        UpdateToggleButtons();
        OnPlayheadChanged();
        _ = DetectGpuAsync();
        UpdateCacheText();
    }

    /// <summary>Called by App after Show(): command-line project, crash recovery, FFmpeg check.</summary>
    public void StartupWithArgs(string[] args)
    {
        if (_s.Tools == null)
        {
            PreviewMessage.Text = "FFmpeg was not found.\nPut ffmpeg.exe and ffprobe.exe into the 'ffmpeg' folder next to BadCUT.exe\n(the release zip already contains them), then restart.";
            SetStatus("FFmpeg missing — import, preview and export are disabled", warn: true);
        }
        var problems = _commands.LoadOverrides();
        if (problems.Count > 0) SetStatus("Keyboard shortcuts: " + string.Join("; ", problems), warn: true);
        if (!OfferRecovery() && args.Length > 0 && args[0].EndsWith(ProjectIO.ProjectStore.Extension, StringComparison.OrdinalIgnoreCase))
            OpenProject(args[0]);
        Timeline.ZoomToFit();
    }

    private void OnProjectChanged()
    {
        var p = _s.Project;
        string dirty = _s.History.IsDirty ? " •" : "";
        TitleText.Text = $"{p.Name}{dirty}";
        Title = $"{p.Name}{dirty} — BadCUT";
        StatusProject.Text = "Project: " + p.Name;
        StatusFormat.Text = $"{p.Settings.Width} × {p.Settings.Height}   {FrameRates.Describe(p.Settings.FrameRate)}   Stereo {p.Settings.SampleRate / 1000.0:0.#} kHz";
        PreviewTitle.Text = $"Preview ({p.Settings.Width}×{p.Settings.Height}, {FrameRates.Describe(p.Settings.FrameRate)})";
        DurationText.Text = "/ " + Timecode.Format(_s.Sequence.Duration, _s.Fps);
        RefreshMediaList();
        RefreshMixer();
        UpdateScrollBars();
        if (!_playing) _preview.RequestFrame();
        CommandManager.InvalidateRequerySuggested();
    }

    private void OnPlayheadChanged()
    {
        TimecodeText.Text = Timecode.Format(_s.Playhead, _s.Fps);
        if (!_playing) _preview.RequestFrame();
        else if (!_playbackDriving) SeekPlayback();
    }

    private void SetStatus(string text, bool warn = false)
    {
        StatusMessage.Text = text;
        StatusMessage.Foreground = (System.Windows.Media.Brush)FindResource(warn ? "Warn" : "Text");
        App.Log(warn ? "WARN" : "INFO", text);
    }

    private async Task DetectGpuAsync()
    {
        if (_s.Tools == null) { StatusGpu.Text = "GPU: unknown (no FFmpeg)"; return; }
        StatusGpu.Text = "GPU: detecting encoders…";
        try
        {
            var caps = await Task.Run(() => EncoderCapabilities.DetectAsync(_s.Tools));
            var hw = caps.Where(c => c.Encoder.IsHardware && c.Available).Select(c => c.Encoder).ToList();
            string decode = "Preview/compositing: CPU (interim engine)";
            if (hw.Count > 0)
            {
                string vendors = string.Join(", ", hw.Select(e => e.Vendor).Distinct());
                string codecs = string.Join("/", hw.Select(e => e.Family.ToString().ToUpperInvariant()).Distinct());
                StatusGpu.Text = $"GPU encode: {vendors} ({codecs})";
                StatusGpu.Foreground = (System.Windows.Media.Brush)FindResource("Good");
            }
            else
            {
                StatusGpu.Text = "GPU encode: none — software encoding";
            }
            StatusGpu.ToolTip = decode + "\n\n" + string.Join("\n", caps.Select(c => $"{(c.Available ? "✓" : "✗")} {c.Encoder.FfmpegName,-12} {c.Encoder.Vendor}{(c.Reason != null ? "  — " + c.Reason : "")}"));
        }
        catch (Exception ex)
        {
            StatusGpu.Text = "GPU: detection failed";
            App.Log("GPU", ex.ToString());
        }
    }

    private void UpdateCacheText()
    {
        _ = Task.Run(() =>
        {
            long bytes = 0;
            try { bytes = _s.Cache.SizeBytes(); } catch { }
            Dispatcher.BeginInvoke(() => CacheText.Text = $"Cache: {bytes / 1048576.0:0} MB");
        });
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!ConfirmDiscardChanges()) { e.Cancel = true; return; }
        _queue?.CancelAll();
        _preview.CancelPrerender();
        StopPlayback();
        SaveFloatingLayout();
        _closingMain = true;                                  // torn-off panels close with the editor, not "put back"
        _settings.LeftPanelWidth = LeftWidthToSave;
        _settings.RightPanelWidth = RightWidthToSave;
        _settings.TimelineHeight = TimelineRow.ActualHeight;
        _settings.PreviewQuality = _preview.QualityDivisor;
        _settings.Save();
        DiscardAutosaves();   // clean exit: no recovery prompt next time
        try { _s.Cache.Trim(_settings.CacheLimitMB * 1024 * 1024); } catch { }
    }
}
