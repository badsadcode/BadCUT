using BadCut.Core.Model;
using BadCut.Decode;

namespace BadCut.Gpu;

/// <summary>
/// Milestone 2, step 4: preview frames from the GPU. Combines the <see cref="FrameServer"/> (decoded frames) with the
/// <see cref="Compositor"/> on ONE render thread (a D3D11 device context is single-threaded).
///
/// Requests are "latest wins": a new request replaces one that hasn't started (that one completes with null), and
/// one that is waiting for the decoder is abandoned (its frame requests are cancelled through a new FrameServer
/// generation). So dragging the playhead shows the newest position, never a backlog. UI-free, so it is unit-tested.
///
/// The caller passes a project SNAPSHOT that it will not mutate: the render thread reads it while the UI edits the
/// live model.
/// </summary>
public sealed class GpuPreviewRenderer : IDisposable
{
    private sealed class Request(Project project, Guid sequenceId, long time, int width, int height)
    {
        public readonly Project Project = project;
        public readonly Guid SequenceId = sequenceId;
        public readonly long Time = time;
        public readonly int Width = width, Height = height;
        public readonly TaskCompletionSource<CompositeFrame?> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Superseded;
    }

    private readonly GpuDevice _gpu;
    private readonly Compositor _compositor;
    private readonly object _gate = new();
    private readonly Thread _thread;
    private Request? _pending, _running;
    private bool _stop;

    public FrameServer Frames { get; }
    /// <summary>Title images (exporter's drawtext, cached). Null: titles are reported as not on the GPU.</summary>
    public Func<TitleSettings, int, int, int, byte[]?>? TitleImages { get; set; }
    public string DeviceDescription => _gpu.Description;
    public bool IsSoftware => _gpu.IsSoftware;

    private GpuPreviewRenderer(GpuDevice gpu, FrameServer frames)
    {
        _gpu = gpu;
        Frames = frames;
        _compositor = new Compositor(gpu);
        _thread = new Thread(Run) { IsBackground = true, Name = "BadCUT GPU preview" };
        _thread.Start();
    }

    /// <summary>Null (with the reason) when native decoding or Direct3D 11 is unavailable: use the CPU preview then.</summary>
    public static GpuPreviewRenderer? TryCreate(out string reason, long cacheBudgetBytes = 768L * 1024 * 1024)
    {
        if (!NativeFfmpeg.TryInitialize()) { reason = "native decoding unavailable: " + NativeFfmpeg.Status; return null; }
        var gpu = GpuDevice.TryCreate(out reason);
        if (gpu == null) return null;
        try { return new GpuPreviewRenderer(gpu, new FrameServer(cacheBudgetBytes)); }
        catch (Exception ex) { gpu.Dispose(); reason = "GPU compositor failed to start: " + ex.Message; return null; }
    }

    /// <summary>
    /// Composites <paramref name="time"/>. Completes with null if a newer request superseded this one, and with an
    /// exception if a frame could not be decoded (e.g. unsupported file): the caller falls back to the CPU preview.
    /// </summary>
    public Task<CompositeFrame?> RenderAsync(Project snapshot, Guid sequenceId, long time, int width, int height)
    {
        var r = new Request(snapshot, sequenceId, time, width, height);
        lock (_gate)
        {
            if (_stop) { r.Done.TrySetResult(null); return r.Done.Task; }
            if (_pending != null) { _pending.Done.TrySetResult(null); }               // never started: just drop it
            if (_running != null) { _running.Superseded = true; Frames.NewGeneration(); } // stop waiting for its frames
            _pending = r;
            Monitor.Pulse(_gate);
        }
        return r.Done.Task;
    }

    private void Run()
    {
        while (true)
        {
            Request r;
            lock (_gate)
            {
                while (!_stop && _pending == null) Monitor.Wait(_gate);
                if (_stop) break;
                r = _pending!;
                _pending = null;
                _running = r;
            }
            try
            {
                var seq = r.Project.Sequences.First(s => s.Id == r.SequenceId);
                var frame = _compositor.Render(r.Project, seq, r.Time, r.Width, r.Height, (media, t) => FrameFor(r, media, t), TitleImages);
                r.Done.TrySetResult(r.Superseded ? null : frame);
            }
            catch (Exception) when (r.Superseded) { r.Done.TrySetResult(null); }
            catch (OperationCanceledException) { r.Done.TrySetResult(null); }
            catch (Exception ex) { r.Done.TrySetException(ex); }
            finally { lock (_gate) _running = null; }
        }
        lock (_gate) { _pending?.Done.TrySetResult(null); _pending = null; }
    }

    /// <summary>A decoded frame for the compositor: from the cache, or wait for the file's decode worker.</summary>
    private DecodedFrame? FrameFor(Request r, MediaAsset media, long time)
    {
        if (r.Superseded) throw new OperationCanceledException();
        return Frames.TryGetCached(media.Path, time) ?? Frames.GetFrameAsync(media.Path, time).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stop = true;
            if (_running != null) _running.Superseded = true;
            Monitor.Pulse(_gate);
        }
        Frames.NewGeneration();
        _thread.Join(TimeSpan.FromSeconds(5));
        Frames.Dispose();
        _compositor.Dispose();
        _gpu.Dispose();
    }
}
