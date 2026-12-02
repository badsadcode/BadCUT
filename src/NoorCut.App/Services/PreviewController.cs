using System.IO;
using System.Windows.Media.Imaging;
using NoorCut.Core.Time;
using NoorCut.Export;

namespace NoorCut.App.Services;

/// <summary>
/// Interim preview pipeline (Milestone 1, honest about it):
///  • Paused/scrubbing: renders the exact composite frame at the playhead via <see cref="FrameRenderer"/>
///    (debounced, cancellable, generation-checked, LRU cached).
///  • Playback: renders a fast low-res "prerender" of the timeline (same filter graph as export) and plays
///    it with synced audio. Any edit marks the prerender stale.
/// Milestone 2 replaces both with the D3D11 compositor + WASAPI audio clock.
/// </summary>
public sealed class PreviewController
{
    private readonly EditorSession _s;
    private CancellationTokenSource? _frameCts;
    private long _generation;
    private readonly LinkedList<(string Key, BitmapSource Bmp)> _lru = new();
    private const int LruSize = 90;

    public PreviewController(EditorSession s) => _s = s;

    public event Action<BitmapSource?, string>? FrameReady;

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
