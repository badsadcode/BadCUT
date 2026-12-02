namespace BadCut.Decode;

/// <summary>
/// Decoded frames kept in memory up to a byte budget, least-recently-used dropped first.
///
/// Frames are filed per media file and found by TIME: each frame knows the interval it is on screen
/// (<see cref="DecodedFrame.ShownFrom"/>..<see cref="DecodedFrame.ShownUntil"/>), so "what's shown at t" is one
/// ordered lookup, no decoder needed. Thread-safe (one lock; every operation is short).
///
/// Eviction is least-recently-used EXCEPT for protected ranges (playback look-ahead windows): during playback the
/// frames being looked at are the ones just played, so plain LRU would throw away the upcoming frames first and
/// force them to be decoded again. Protected frames go only when nothing else is left (the budget is hard).
/// </summary>
public sealed class FrameCache
{
    private sealed class Entry(string key, DecodedFrame frame)
    {
        public readonly string Key = key;
        public readonly DecodedFrame Frame = frame;
        public LinkedListNode<Entry>? Node;
    }

    private readonly object _gate = new();
    // Per file: frames ordered by Time (unique per file, so it can be the key).
    private readonly Dictionary<string, SortedList<long, Entry>> _byFile = [];
    private readonly LinkedList<Entry> _lru = new();          // front = most recently used
    private readonly Dictionary<string, (long From, long To)> _protected = [];
    private long _bytes;

    public FrameCache(long budgetBytes) => BudgetBytes = Math.Max(1, budgetBytes);

    public long BudgetBytes { get; }
    public long Bytes { get { lock (_gate) return _bytes; } }
    public int Count { get { lock (_gate) return _lru.Count; } }
    public long Hits, Misses, Evictions;

    /// <summary>The frame on screen at <paramref name="time"/> in <paramref name="key"/> (a file path), or null.</summary>
    public DecodedFrame? TryGet(string key, long time)
    {
        lock (_gate)
        {
            if (_byFile.TryGetValue(key, out var frames) && FindShownAt(frames, time) is { } e)
            {
                Touch(e);
                Hits++;
                return e.Frame;
            }
            Misses++;
            return null;
        }
    }

    /// <summary>True if the frame at <paramref name="time"/> is cached, without counting a hit or refreshing it.</summary>
    public bool Contains(string key, long time)
    {
        lock (_gate) return _byFile.TryGetValue(key, out var frames) && FindShownAt(frames, time) != null;
    }

    /// <summary>Where the cached run of frames starting at <paramref name="time"/> ends (for look-ahead), or null.</summary>
    public long? CoveredUntil(string key, long time)
    {
        lock (_gate)
        {
            if (!_byFile.TryGetValue(key, out var frames)) return null;
            var e = FindShownAt(frames, time);
            if (e == null) return null;
            long until = e.Frame.ShownUntil;
            while (until != long.MaxValue && frames.TryGetValue(until, out var next)) until = next.Frame.ShownUntil;
            return until;
        }
    }

    /// <summary>Protect frames of <paramref name="key"/> shown during [from, to) from eviction (replaces the previous range).</summary>
    public void Protect(string key, long from, long to)
    {
        lock (_gate) _protected[key] = (from, to);
    }

    public void Unprotect(string key)
    {
        lock (_gate) _protected.Remove(key);
    }

    /// <summary>Bytes of cached frames of <paramref name="key"/> shown during [from, to).</summary>
    public long BytesInRange(string key, long from, long to)
    {
        lock (_gate)
        {
            if (!_byFile.TryGetValue(key, out var frames)) return 0;
            long sum = 0;
            foreach (var e in frames.Values)
                if (e.Frame.ShownUntil > from && e.Frame.ShownFrom < to) sum += e.Frame.SizeBytes;
            return sum;
        }
    }

    public void Add(string key, DecodedFrame frame)
    {
        lock (_gate)
        {
            if (!_byFile.TryGetValue(key, out var frames)) _byFile[key] = frames = [];
            if (frames.TryGetValue(frame.Time, out var existing)) { Touch(existing); return; }
            var e = new Entry(key, frame);
            frames.Add(frame.Time, e);
            e.Node = _lru.AddFirst(e);
            _bytes += frame.SizeBytes;
            // Evict until within budget: least-recently-used unprotected frames first; protected ones only as a last
            // resort; never the frame just added.
            while (_bytes > BudgetBytes)
            {
                var victim = _lru.Last;
                while (victim != null && (victim.Value == e || IsProtected(victim.Value))) victim = victim.Previous;
                victim ??= _lru.Last!.Value == e ? _lru.Last.Previous : _lru.Last;
                if (victim == null) break;
                Remove(victim.Value);
            }
        }
    }

    /// <summary>Forget every frame of one file (e.g. it was replaced or relinked).</summary>
    public void Remove(string key)
    {
        lock (_gate)
        {
            if (!_byFile.TryGetValue(key, out var frames)) return;
            foreach (var e in frames.Values.ToList()) Remove(e);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _byFile.Clear();
            _protected.Clear();
            _lru.Clear();
            _bytes = 0;
        }
    }

    private void Remove(Entry e)
    {
        _lru.Remove(e.Node!);
        var frames = _byFile[e.Key];
        frames.Remove(e.Frame.Time);
        if (frames.Count == 0) _byFile.Remove(e.Key);
        _bytes -= e.Frame.SizeBytes;
        Evictions++;
    }

    private bool IsProtected(Entry e) =>
        _protected.TryGetValue(e.Key, out var r) && e.Frame.ShownUntil > r.From && e.Frame.ShownFrom < r.To;

    private void Touch(Entry e)
    {
        _lru.Remove(e.Node!);
        _lru.AddFirst(e.Node!);
    }

    /// <summary>Binary search for the last frame with Time ≤ t, then check its shown interval covers t.</summary>
    private static Entry? FindShownAt(SortedList<long, Entry> frames, long time)
    {
        var keys = frames.Keys;
        int lo = 0, hi = keys.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >>> 1;
            if (keys[mid] <= time) { found = mid; lo = mid + 1; } else hi = mid - 1;
        }
        if (found < 0)
        {
            // Before every cached frame: only the stream's first frame (ShownFrom = MinValue) can cover it.
            return keys.Count > 0 && frames.Values[0].Frame.IsShownAt(time) ? frames.Values[0] : null;
        }
        var e = frames.Values[found];
        return e.Frame.IsShownAt(time) ? e : null;
    }
}
