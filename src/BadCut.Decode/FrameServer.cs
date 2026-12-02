namespace BadCut.Decode;

/// <summary>Counters for Diagnostics and tests.</summary>
public sealed record FrameServerStats(int OpenDecoders, int PendingRequests, long Decoded, long Prefetched, long Cancelled,
    long CacheHits, long CacheMisses, long CacheBytes, long CacheBudget);

/// <summary>
/// Serves decoded frames to the preview (Milestone 2, step 2). One background worker per media file owns that file's
/// <see cref="VideoDecoder"/>; frames land in a shared, memory-budgeted <see cref="FrameCache"/>.
///
/// Rules, kept simple on purpose:
/// • A request is answered from the cache when possible, otherwise queued for the file's worker.
/// • Scrubbing: call <see cref="NewGeneration"/> when the playhead jumps. Requests from older generations that
///   haven't started are CANCELLED rather than decoded, and each worker serves its NEWEST request first, so the
///   picture follows the mouse instead of replaying the drag.
/// • Playback: <see cref="Prefetch"/> gives a file a look-ahead window; its worker decodes it while idle (never more
///   than its share of the cache), and the cache protects the window from eviction while it is active.
/// • At most <c>maxOpenDecoders</c> files stay open; the least recently used idle worker is closed beyond that.
/// Forward look-ahead only for now; reverse playback is a later step.
/// </summary>
public sealed class FrameServer : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Worker> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly int _maxOpenDecoders;
    private long _generation, _decoded, _prefetched, _cancelled;
    private int _activeWindows;           // look-ahead windows currently set (for each window's share of the cache)
    private bool _disposed;

    public FrameServer(long cacheBudgetBytes = 768L * 1024 * 1024, int maxOpenDecoders = 6)
    {
        Cache = new FrameCache(cacheBudgetBytes);
        _maxOpenDecoders = Math.Max(1, maxOpenDecoders);
    }

    public FrameCache Cache { get; }
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>The playhead jumped (scrub, seek): pending requests from before this call are dropped.</summary>
    public long NewGeneration() => Interlocked.Increment(ref _generation);

    /// <summary>The cached frame shown at <paramref name="time"/>, or null (never blocks, never decodes).</summary>
    public DecodedFrame? TryGetCached(string path, long time) => Cache.TryGet(path, time);

    /// <summary>The frame shown at <paramref name="time"/>: from the cache, or decoded by the file's worker.</summary>
    public Task<DecodedFrame> GetFrameAsync(string path, long time, CancellationToken ct = default)
    {
        if (Cache.TryGet(path, time) is { } hit) return Task.FromResult(hit);
        var req = new Request(time, Generation, ct);
        WorkerFor(path).Enqueue(req);
        return req.Completion.Task;
    }

    /// <summary>Keep [<paramref name="from"/>, <paramref name="to"/>) of this file decoded ahead (replaces its previous window).</summary>
    public void Prefetch(string path, long from, long to) => WorkerFor(path).SetWindow(from, to);

    public void StopPrefetch(string path)
    {
        lock (_gate) if (_workers.TryGetValue(path, out var w)) w.SetWindow(null, null);
    }

    public FrameServerStats Stats
    {
        get
        {
            lock (_gate)
                return new(_workers.Count, _workers.Values.Sum(w => w.PendingCount), Interlocked.Read(ref _decoded), Interlocked.Read(ref _prefetched),
                    Interlocked.Read(ref _cancelled), Cache.Hits, Cache.Misses, Cache.Bytes, Cache.BudgetBytes);
        }
    }

    /// <summary>Waits until no worker has queued requests or look-ahead left (tests, benchmarks).</summary>
    public async Task WhenIdleAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            lock (_gate) if (_workers.Values.All(w => w.IsIdle)) return;
            if (DateTime.UtcNow > until) throw new TimeoutException("FrameServer did not become idle.");
            await Task.Delay(5).ConfigureAwait(false);
        }
    }

    private Worker WorkerFor(string path)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workers.TryGetValue(path, out var w)) { w.LastUsed = DateTime.UtcNow; return w; }
            // Respect the open-decoder limit: close the least recently used idle worker(s).
            while (_workers.Count >= _maxOpenDecoders)
            {
                var idle = _workers.Values.Where(x => x.IsIdle).OrderBy(x => x.LastUsed).FirstOrDefault();
                if (idle == null) break;                       // all busy: allow going over briefly
                _workers.Remove(idle.Path);
                idle.Stop();
            }
            w = new Worker(this, path);
            _workers[path] = w;
            return w;
        }
    }

    public void Dispose()
    {
        List<Worker> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _workers.Values];
            _workers.Clear();
        }
        foreach (var w in all) w.Stop();
        foreach (var w in all) w.Join(TimeSpan.FromSeconds(5));
    }

    // ------------------------------------------------------------------ internals

    private sealed class Request(long time, long generation, CancellationToken ct)
    {
        public readonly long Time = time;
        public readonly long Generation = generation;
        public readonly CancellationToken Token = ct;
        public readonly TaskCompletionSource<DecodedFrame> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Worker
    {
        private readonly FrameServer _server;
        private readonly object _gate = new();
        private readonly List<Request> _requests = [];
        private readonly Thread _thread;
        private VideoDecoder? _decoder;
        private Exception? _openError;
        private long? _windowFrom, _windowTo;
        private bool _stop, _windowDone = true, _busy;

        public string Path { get; }
        public DateTime LastUsed = DateTime.UtcNow;

        public Worker(FrameServer server, string path)
        {
            _server = server;
            Path = path;
            _thread = new Thread(Run) { IsBackground = true, Name = "BadCUT decode: " + System.IO.Path.GetFileName(path), Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public int PendingCount { get { lock (_gate) return _requests.Count; } }
        public bool IsIdle { get { lock (_gate) return _requests.Count == 0 && _windowDone && !_busy; } }

        public void Enqueue(Request r)
        {
            lock (_gate)
            {
                if (_stop) { r.Completion.TrySetCanceled(); return; }
                _requests.Add(r);
                Monitor.Pulse(_gate);
            }
        }

        public void SetWindow(long? from, long? to)
        {
            lock (_gate)
            {
                bool had = _windowFrom != null, has = from != null && to != null && to > from;
                if (had != has) Interlocked.Add(ref _server._activeWindows, has ? 1 : -1);
                _windowFrom = has ? from : null;
                _windowTo = has ? to : null;
                _windowDone = !has;
                if (has) _server.Cache.Protect(Path, from!.Value, to!.Value); else _server.Cache.Unprotect(Path);
                Monitor.Pulse(_gate);
            }
        }

        public void Stop()
        {
            lock (_gate)
            {
                _stop = true;
                Monitor.Pulse(_gate);
            }
        }

        public void Join(TimeSpan timeout) => _thread.Join(timeout);

        private void Run()
        {
            try
            {
                while (true)
                {
                    Request? job = null;
                    long? prefetchAt = null;
                    lock (_gate)
                    {
                        while (!_stop && _requests.Count == 0 && _windowDone) Monitor.Wait(_gate);
                        if (_stop) break;
                        DropStale();
                        if (_requests.Count > 0)
                        {
                            job = _requests[^1];                               // newest first: follow the playhead
                            _requests.RemoveAt(_requests.Count - 1);
                        }
                        else if (!_windowDone)
                        {
                            prefetchAt = NextToPrefetch();
                            if (prefetchAt == null) _windowDone = true;
                        }
                        _busy = job != null || prefetchAt != null;
                    }

                    if (job != null) Serve(job);
                    else if (prefetchAt is long t) PrefetchOne(t);
                    lock (_gate) _busy = false;
                }
            }
            finally
            {
                lock (_gate)
                {
                    foreach (var r in _requests) r.Completion.TrySetCanceled();
                    _requests.Clear();
                }
                SetWindow(null, null);                                          // release the window's protection and share
                _decoder?.Dispose();
            }
        }

        /// <summary>Cancel requests that are cancelled or belong to an older generation (called under the lock).</summary>
        private void DropStale()
        {
            long current = _server.Generation;
            for (int i = _requests.Count - 1; i >= 0; i--)
            {
                var r = _requests[i];
                if (r.Generation >= current && !r.Token.IsCancellationRequested) continue;
                r.Completion.TrySetCanceled(r.Token.IsCancellationRequested ? r.Token : CancellationToken.None);
                _requests.RemoveAt(i);
                Interlocked.Increment(ref _server._cancelled);
            }
        }

        /// <summary>The first time in the window not already cached, or null when the window is done (under the lock).</summary>
        private long? NextToPrefetch()
        {
            if (_windowFrom is not long from || _windowTo is not long to) return null;
            // Each window gets an equal share of the cache, with one share left for everything else.
            long share = _server.Cache.BudgetBytes / (Math.Max(1, Volatile.Read(ref _server._activeWindows)) + 1);
            if (_server.Cache.BytesInRange(Path, from, to) >= share) return null;
            long t = from;
            while (t < to)
            {
                if (_server.Cache.CoveredUntil(Path, t) is not long covered) return t;
                if (covered == long.MaxValue) return null;                        // cached through the last frame
                t = covered;
            }
            return null;
        }

        private void Serve(Request r)
        {
            try
            {
                if (_server.Cache.TryGet(Path, r.Time) is { } cached) { r.Completion.TrySetResult(cached); return; }
                var frame = Decoder().GetFrameAt(r.Time);
                _server.Cache.Add(Path, frame);
                Interlocked.Increment(ref _server._decoded);
                r.Completion.TrySetResult(frame);
            }
            catch (Exception ex) { r.Completion.TrySetException(ex); }
        }

        private void PrefetchOne(long time)
        {
            try
            {
                var frame = Decoder().GetFrameAt(time);
                _server.Cache.Add(Path, frame);
                Interlocked.Increment(ref _server._prefetched);
            }
            catch
            {
                lock (_gate) _windowDone = true;                               // can't decode this file: stop looking ahead
            }
        }

        private VideoDecoder Decoder()
        {
            if (_decoder != null) return _decoder;
            if (_openError != null) throw _openError;
            try { return _decoder = VideoDecoder.Open(Path); }
            catch (Exception ex) { _openError = ex; throw; }
        }
    }
}
