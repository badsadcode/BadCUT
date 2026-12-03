using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Gpu;

namespace BadCut.App.Services;

/// <summary>
/// Preview pipeline.
///  • Paused/scrubbing (Milestone 2, step 4): the GPU compositor draws the frame at the playhead from natively decoded
///    frames — no FFmpeg process per frame, latest request wins. A frame the GPU can't draw yet (titles) or a decode
///    failure falls back, for that frame only, to the CPU path below; the badge says which path drew it.
///  • CPU path (Milestone 1): the exact frame via <see cref="FrameRenderer"/> (FFmpeg, debounced, LRU cached).
///  • Playback: still a fast low-res "prerender" played with its audio, until the real-time audio engine (step 5).
/// </summary>
public sealed class PreviewController : IDisposable
{
    private readonly EditorSession _s;
    private CancellationTokenSource? _frameCts;
    private long _generation;
    private readonly LinkedList<(string Key, BitmapSource Bmp)> _lru = new();
    private const int LruSize = 90;

    // GPU path
    private GpuPreviewRenderer? _gpu;
    private bool _gpuTried;
    private string _gpuUnavailable = "";
    private WriteableBitmap? _gpuBitmap;
    private TitleImageCache? _titleCache;
    private (long Revision, Project Snapshot)? _snapshot;

    public PreviewController(EditorSession s) => _s = s;

    public event Action<BitmapSource?, string>? FrameReady;

    /// <summary>What drew the last frame, for the preview badge (e.g. "GPU preview · NVIDIA …").</summary>
    public string LastFrameSource { get; private set; } = "";

    /// <summary>The GPU renderer, created on first use (null + reason in <see cref="GpuStatus"/> when unavailable).</summary>
    public GpuPreviewRenderer? Gpu
    {
        get
        {
            if (!_gpuTried)
            {
                _gpuTried = true;
                _gpu = GpuPreviewRenderer.TryCreate(out _gpuUnavailable);
                if (_gpu != null && _s.Tools != null)
                {
                    var titles = new TitleImageCache(_s.Tools);                     // exporter's drawtext, drawn once per title
                    _gpu.TitleImages = titles.Get;
                    _titleCache = titles;
                }
                App.Log("PREVIEW", _gpu != null ? $"GPU preview on {_gpu.DeviceDescription}" : "GPU preview unavailable: " + _gpuUnavailable);
            }
            return _gpu;
        }
    }

    public string GpuStatus => Gpu != null ? $"GPU preview on {Gpu.DeviceDescription}" : "CPU preview: " + _gpuUnavailable;

    public int QualityDivisor { get; set; } = 2;

    /// <summary>History revision of the most recently delivered frame (-1 = none). Lets tests wait for a current frame.</summary>
    public long LastFrameRevision { get; private set; } = -1;

    public async void RequestFrame()
    {
        if (_s.Tools == null) { FrameReady?.Invoke(null, "FFmpeg not found — preview unavailable"); return; }
        if (!_s.Sequence.AllClips.Any())
        {
            // Nothing to composite: don't spawn FFmpeg for a black frame.
            _frameCts?.Cancel();
            ++_generation;
            LastFrameRevision = _s.History.Revision;
            FrameReady?.Invoke(null, "");
            return;
        }
        long t = FrameRates.SnapToFrame(_s.Playhead, _s.Fps);
        int w = Math.Max(160, _s.Project.Settings.Width / QualityDivisor), h = Math.Max(90, _s.Project.Settings.Height / QualityDivisor);
        if (Gpu != null && await TryGpuFrameAsync(t, w, h)) return;
        string key = $"{_s.History.Revision}:{t}:{w}";
        var hit = _lru.FirstOrDefault(x => x.Key == key);
        if (hit.Bmp != null) { LastFrameRevision = _s.History.Revision; FrameReady?.Invoke(hit.Bmp, ""); return; }

        _frameCts?.Cancel();
        var cts = _frameCts = new CancellationTokenSource();
        long gen = ++_generation;
        long rev = _s.History.Revision;
        try
        {
            await Task.Delay(45, cts.Token);   // debounce scrubbing
            var project = Core.Serialization.ProjectJson.DeepClone(_s.Project);
            foreach (var m in project.Media) m.IsMissing = _s.Project.FindMedia(m.Id)?.IsMissing ?? false;
            var seqId = _s.Sequence.Id;
            var png = await Task.Run(() => FrameRenderer.RenderPngAsync(_s.Tools, project, project.Sequences.First(x => x.Id == seqId), t, w, h, cts.Token), cts.Token);
            if (gen != _generation) return;    // a newer request won
            if (png == null) { FrameReady?.Invoke(null, "Could not render this frame (see log)"); return; }
            var bmp = AssetService.LoadFrozen(png);
            _lru.AddFirst((key, bmp));
            while (_lru.Count > LruSize) _lru.RemoveLast();
            LastFrameRevision = rev;
            if (string.IsNullOrEmpty(LastFrameSource) || LastFrameSource.StartsWith("GPU")) LastFrameSource = "CPU preview (FFmpeg)";
            FrameReady?.Invoke(bmp, "");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            App.Log("PREVIEW", ex.ToString());
            if (gen == _generation) FrameReady?.Invoke(null, ex.Message);
        }
    }

    /// <summary>
    /// Draws the frame on the GPU and shows it. False when this frame needs the CPU path (titles, decode failure);
    /// true when it was shown or superseded by a newer request.
    /// </summary>
    private async Task<bool> TryGpuFrameAsync(long t, int w, int h)
    {
        _frameCts?.Cancel();                                       // a pending CPU frame is now stale
        long gen = ++_generation;
        long rev = _s.History.Revision;
        CompositeFrame? frame;
        try
        {
            frame = await Gpu!.RenderAsync(Snapshot(), _s.Sequence.Id, t, w, h);
        }
        catch (Exception ex)
        {
            App.Log("PREVIEW", "GPU frame failed, using the CPU preview: " + ex.Message);
            LastFrameSource = "CPU preview (GPU could not draw this frame: " + ex.Message + ")";
            return false;
        }
        if (frame == null || gen != _generation) return true;      // superseded by a newer request
        if (frame.NotOnGpu.Count > 0)
        {
            LastFrameSource = $"CPU preview ({string.Join(", ", frame.NotOnGpu)} could not be drawn on the GPU)";
            return false;
        }
        if (_gpuBitmap == null || _gpuBitmap.PixelWidth != frame.Width || _gpuBitmap.PixelHeight != frame.Height)
            _gpuBitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
        _gpuBitmap.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.Bgra, frame.Width * 4, 0);
        LastFrameSource = $"GPU preview · {(_gpu!.IsSoftware ? "software (WARP)" : _gpu.DeviceDescription)}";
        _lastShownTime = t;
        LastFrameRevision = rev;
        FrameReady?.Invoke(_gpuBitmap, "");
        return true;
    }

    /// <summary>
    /// A copy of the project for the render thread, refreshed only when the edit history changes (scrubbing reuses it).
    /// IsMissing isn't serialized, so it's copied over.
    /// </summary>
    private Project Snapshot()
    {
        long rev = _s.History.Revision;
        if (_snapshot is { } snap && snap.Revision == rev) return snap.Snapshot;
        var copy = Core.Serialization.ProjectJson.DeepClone(_s.Project);
        foreach (var m in copy.Media) m.IsMissing = _s.Project.FindMedia(m.Id)?.IsMissing ?? false;
        _snapshot = (rev, copy);
        return copy;
    }

    public void Dispose() => _gpu?.Dispose();

    // ------------------------------------------------------------------ live playback (step 5)

    /// <summary>The project snapshot the GPU and the live audio read (refreshed per edit revision).</summary>
    public Project LiveSnapshot() => Snapshot();

    /// <summary>Live playback measurements: frames shown and how far each lagged the audio clock when it appeared.</summary>
    public sealed class LiveStats
    {
        public int Requested, Shown;
        public double LagSumMs, LagMaxMs;
        public override string ToString() => Shown == 0 ? "no frames shown"
            : $"{Shown} of {Requested} video frames shown ({Requested - Shown} dropped); video behind audio by {LagSumMs / Shown:0.0} ms on average, {LagMaxMs:0.0} ms at worst";
    }

    public LiveStats Live { get; private set; } = new();
    public void ResetLiveStats() { Live = new(); _lastLiveRequest = long.MinValue; }
    private long _lastShownTime = long.MinValue, _lastLiveRequest = long.MinValue;

    /// <summary>
    /// During live playback: draw the frame at the audio clock on the GPU (latest wins, no CPU fallback), and record
    /// how far it lags the clock (<paramref name="clockNow"/>) at the moment it is shown.
    /// </summary>
    public async void RequestLiveFrame(long t, Func<long> clockNow)
    {
        if (Gpu == null) return;
        int w = Math.Max(160, _s.Project.Settings.Width / QualityDivisor), h = Math.Max(90, _s.Project.Settings.Height / QualityDivisor);
        long snapped = FrameRates.SnapToFrame(t, _s.Fps);
        if (snapped == _lastLiveRequest) return;                           // same video frame as last refresh (144 Hz screens)
        _lastLiveRequest = snapped;
        var stats = Live;
        stats.Requested++;
        await TryGpuFrameAsync(snapped, w, h);
        if (_lastShownTime != snapped || stats != Live) return;            // superseded (dropped) or a new run
        double lagMs = Flicks.ToSeconds(clockNow() - snapped) * 1000;
        stats.Shown++;
        stats.LagSumMs += lagMs;
        stats.LagMaxMs = Math.Max(stats.LagMaxMs, lagMs);
    }

    /// <summary>Draws every title on the timeline ahead (once each), so live playback never waits for FFmpeg.</summary>
    public void PrewarmTitles()
    {
        if (_titleCache == null) return;
        int w = Math.Max(160, _s.Project.Settings.Width / QualityDivisor), h = Math.Max(90, _s.Project.Settings.Height / QualityDivisor);
        var titles = _s.Sequence.VideoTracks.Where(t => !t.Hidden).SelectMany(t => t.Clips).Where(c => c.Kind == ClipKind.Title && c.Title != null).Select(c => c.Title!).ToList();
        Parallel.ForEach(titles, t => _titleCache.Get(t, w, h, -1));
    }

    /// <summary>Keeps the next ~0.6 s of every clip on screen now (or about to be) decoded ahead.</summary>
    public void PrefetchAround(long t)
    {
        if (Gpu == null) return;
        var snap = Snapshot();
        var seq = snap.Sequences.First(x => x.Id == _s.Sequence.Id);
        var seen = new HashSet<string>();
        foreach (long probe in new[] { t, t + Flicks.FromSeconds(0.4) })
            foreach (var layer in Timeline.TimelineEvaluator.EvaluateVideo(snap, seq, probe))
                if (layer.Media is { HasVideo: true, IsMissing: false } m && seen.Add(m.Path))
                    Gpu.Frames.Prefetch(m.Path, layer.SourceTime, layer.SourceTime + (long)(Flicks.FromSeconds(0.6) * Math.Max(1, layer.Clip.Speed)));
    }

    // ------------------------------------------------------------------ prerender for playback

    public string? PrerenderPath { get; private set; }
    public long PrerenderRevision { get; private set; } = -1;
    public long PrerenderStart { get; private set; }
    public bool PrerenderValid => PrerenderPath != null && PrerenderRevision == _s.History.Revision && File.Exists(PrerenderPath);
    private CancellationTokenSource? _prerenderCts;
    public bool IsPrerendering => _prerenderCts != null;

    public async Task<bool> PrerenderAsync(IProgress<double> progress)
    {
        if (_s.Tools == null) return false;
        _prerenderCts?.Cancel();
        var cts = _prerenderCts = new CancellationTokenSource();
        try
        {
            long end = _s.Sequence.Duration;
            if (end <= 0) return false;
            long rev = _s.History.Revision;
            string dir = Path.Combine(_s.Cache.Root, "prerender");
            Directory.CreateDirectory(dir);
            foreach (var old in Directory.GetFiles(dir)) try { File.Delete(old); } catch { }
            string target = Path.Combine(dir, $"preview_{rev}_{Guid.NewGuid():N}.mp4");
            var prof = ExportPresets.Get("Preview (fast, quarter res)");
            var job = new ExportJob(_s.Project, _s.Sequence.Id, prof, target, 0, end) { AllowOverwrite = true };
            var res = await ExportRunner.RunAsync(_s.Tools, job, new Progress<ExportProgress>(p => progress.Report(p.Fraction)), cts.Token);
            if (!res.Success) { App.Log("PRERENDER", res.Error ?? "cancelled"); return false; }
            PrerenderPath = res.OutputPath;
            PrerenderRevision = rev;
            PrerenderStart = 0;
            return true;
        }
        finally
        {
            if (_prerenderCts == cts) _prerenderCts = null;
        }
    }

    public void CancelPrerender() => _prerenderCts?.Cancel();
}
