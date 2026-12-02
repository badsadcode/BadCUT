using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Gpu;
using BadCut.Playback;
using BadCut.Timeline;

namespace BadCut.App.Services;

/// <summary>
/// The Trimmer's engine: one file, a cursor, In/Out marks, playback. Frames come from its own GPU renderer and sound
/// from the live audio engine, both reading <see cref="Trimmer.BuildProject"/>'s scratch project, so the Trimmer shows
/// and plays exactly what the timeline will. Marks are remembered per file for the session.
/// </summary>
public sealed class TrimmerController : IDisposable
{
    private readonly EditorSession _s;
    private GpuPreviewRenderer? _gpu;
    private bool _gpuTried;
    private string _gpuWhy = "";
    private Project? _project;
    private WriteableBitmap? _bitmap;
    private readonly Dictionary<Guid, (long? In, long? Out, long Position)> _remembered = [];

    // playback
    private AudioPlayback? _audio;
    private Stopwatch? _wallClock;                  // when there's no sound card: play against the wall clock
    private long _playFrom, _lastRequested = long.MinValue;

    public TrimmerController(EditorSession s) => _s = s;

    public MediaAsset? Media { get; private set; }
    public long Position { get; private set; }
    public long? MarkIn { get; private set; }
    public long? MarkOut { get; private set; }
    public bool IsPlaying => _audio != null || _wallClock != null;
    public long Duration => _project?.ActiveSequence.Duration ?? 0;
    public Rational Fps => _project?.Settings.FrameRate ?? _s.Fps;
    public long FrameDuration => _project?.FrameDuration ?? _s.FrameDuration;
    public bool HasVideo => Media is { HasVideo: true } m && m.Kind != MediaKind.Audio;

    /// <summary>The part that goes to the timeline (the marks, or the whole file where one is missing).</summary>
    public TrimRange Selection => Trimmer.Selection(MarkIn, MarkOut, Duration);

    /// <summary>Position or marks changed (redraw the bar and readouts).</summary>
    public event Action? Changed;
    /// <summary>A new picture (null + message when there's nothing to show).</summary>
    public event Action<BitmapSource?, string>? FrameReady;

    private GpuPreviewRenderer? Gpu
    {
        get
        {
            if (!_gpuTried)
            {
                _gpuTried = true;
                _gpu = GpuPreviewRenderer.TryCreate(out _gpuWhy, cacheBudgetBytes: 384L * 1024 * 1024);
            }
            return _gpu;
        }
    }

    /// <summary>Opens a file; <paramref name="range"/> (e.g. a timeline clip's source range) sets the marks.</summary>
    public void Open(MediaAsset media, TrimRange? range = null)
    {
        Stop();
        Remember();
        Media = media;
        _project = media.Kind == MediaKind.Image ? null : Trimmer.BuildProject(media, _s.Fps);
        _lastRequested = long.MinValue;
        if (range is { } r) { MarkIn = r.In; MarkOut = r.Out; Position = r.In; }
        else if (_remembered.TryGetValue(media.Id, out var m)) (MarkIn, MarkOut, Position) = m;
        else { MarkIn = MarkOut = null; Position = 0; }
        Changed?.Invoke();
        RequestFrame();
    }

    private void Remember()
    {
        if (Media != null) _remembered[Media.Id] = (MarkIn, MarkOut, Position);
    }

    public void Seek(long t)
    {
        if (_project == null) return;
        t = Math.Clamp(FrameRates.SnapToFrame(t, Fps), 0, Math.Max(0, Duration - FrameDuration));
        if (IsPlaying) { StartAt(t); return; }
        Position = t;
        Changed?.Invoke();
        RequestFrame();
    }

    public void Step(int frames) => Seek(Position + frames * FrameDuration);

    public void SetIn()
    {
        if (_project == null) return;
        MarkIn = Position;
        if (MarkOut <= MarkIn) MarkOut = null;
        Remember();
        Changed?.Invoke();
    }

    public void SetOut()
    {
        if (_project == null) return;
        MarkOut = Math.Min(Duration, Position + (IsPlaying ? 0 : FrameDuration));   // paused: the frame you see is included
        if (MarkIn >= MarkOut) MarkIn = null;
        Remember();
        Changed?.Invoke();
    }

    public void ClearMarks()
    {
        MarkIn = MarkOut = null;
        Remember();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ playback

    public void TogglePlay()
    {
        if (IsPlaying) { Stop(); return; }
        if (_project == null) return;
        long from = Position >= Duration - FrameDuration ? MarkIn ?? 0 : Position;
        StartAt(from);
    }

    private void StartAt(long t)
    {
        StopClock();
        _playFrom = t;
        Position = t;
        _audio = Media!.AudioStreamCount > 0 ? AudioPlayback.TryStart(_project!, _project!.ActiveSequenceId, t, out var why) : null;
        if (_audio == null) _wallClock = Stopwatch.StartNew();
        if (Gpu != null && HasVideo) Gpu.Frames.Prefetch(Media.Path, t, t + Flicks.FromSeconds(0.8));
        Changed?.Invoke();
    }

    public void Stop()
    {
        if (!IsPlaying) return;
        StopClock();
        Position = FrameRates.SnapToFrame(Position, Fps);
        Changed?.Invoke();
        RequestFrame();
    }

    private void StopClock()
    {
        _audio?.Dispose();
        _audio = null;
        _wallClock = null;
    }

    private long Clock => _audio?.Position ?? _playFrom + Flicks.FromSeconds(_wallClock?.Elapsed.TotalSeconds ?? 0);

    /// <summary>Called every screen refresh: follows the clock while playing.</summary>
    public void Tick()
    {
        if (!IsPlaying || _project == null) return;
        long t = Clock;
        if (t >= Duration) { Position = Math.Max(0, Duration - FrameDuration); Stop(); return; }
        Position = t;
        Changed?.Invoke();
        long snapped = FrameRates.SnapToFrame(t, Fps);
        if (snapped == _lastRequested) return;
        _lastRequested = snapped;
        if (Gpu != null && HasVideo) Gpu.Frames.Prefetch(Media!.Path, snapped, snapped + Flicks.FromSeconds(0.6));
        RequestFrame(snapped);
    }

    // ------------------------------------------------------------------ pictures

    public async void RequestFrame(long? at = null)
    {
        if (Media == null) { FrameReady?.Invoke(null, "Double-click a file in the Media list to open it here."); return; }
        if (Media.Kind == MediaKind.Image) { FrameReady?.Invoke(null, "A still image has nothing to trim: drag it from the Media list."); return; }
        if (Media.IsMissing) { FrameReady?.Invoke(null, "This file is missing."); return; }
        if (!HasVideo) { FrameReady?.Invoke(null, "♪  " + Media.Name); return; }
        if (Gpu == null) { FrameReady?.Invoke(null, "The Trimmer needs the GPU preview: " + _gpuWhy); return; }
        var project = _project!;
        long t = at ?? Position;
        var (w, h) = RenderSize(project.Settings.Width, project.Settings.Height);
        CompositeFrame? frame;
        try { frame = await Gpu.RenderAsync(project, project.ActiveSequenceId, t, w, h); }
        catch (Exception ex) { App.Log("TRIMMER", ex.Message); FrameReady?.Invoke(null, "Could not draw this frame: " + ex.Message); return; }
        if (frame == null || project != _project) return;                   // superseded, or another file opened meanwhile
        if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
            _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
        _bitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
        FrameReady?.Invoke(_bitmap, "");
    }

    /// <summary>The picture size: the file's own, scaled down to fit 1280×720 (it's for choosing, not grading).</summary>
    private static (int W, int H) RenderSize(int w, int h)
    {
        double k = Math.Min(1, Math.Min(1280.0 / w, 720.0 / h));
        return (Math.Max(2, (int)(w * k) / 2 * 2), Math.Max(2, (int)(h * k) / 2 * 2));
    }

    public void Dispose()
    {
        StopClock();
        _gpu?.Dispose();
    }
}
