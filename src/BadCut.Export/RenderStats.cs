using System.Globalization;

namespace BadCut.Export;

/// <summary>Everything worth knowing about a render in progress (the render window's "nerd numbers").</summary>
public sealed record RenderStats
{
    public double Fraction { get; init; }
    /// <summary>Video frames written so far, and how many there will be (0 = audio-only export).</summary>
    public long Frame { get; init; }
    public long TotalFrames { get; init; }
    /// <summary>Seconds of the timeline rendered / to render.</summary>
    public double OutSeconds { get; init; }
    public double TotalSeconds { get; init; }
    /// <summary>Frames per second since the render started, and over the last ~2 seconds.</summary>
    public double AverageFps { get; init; }
    public double CurrentFps { get; init; }
    /// <summary>How many times faster than real time (FFmpeg's "speed").</summary>
    public double Speed { get; init; }
    public long SizeBytes { get; init; }
    public double BitrateKbps { get; init; }
    public long DuplicatedFrames { get; init; }
    public long DroppedFrames { get; init; }
    public TimeSpan Elapsed { get; init; }
    /// <summary>Estimated time left (null until there's enough to go on).</summary>
    public TimeSpan? Remaining { get; init; }

    /// <summary>The file's size at the end, if it keeps growing at this rate.</summary>
    public long? ProjectedSizeBytes => Fraction > 0.03 && SizeBytes > 0 ? (long)(SizeBytes / Fraction) : null;
}

/// <summary>
/// Turns FFmpeg's "-progress" blocks (key=value lines ending with "progress=…") into <see cref="RenderStats"/>.
/// Time left blends the average rate since the start (steady) with the rate over the last 10 s (reacts when a heavy
/// part of the timeline, like a blur or a title stack, speeds up or slows down the render).
/// </summary>
public sealed class RenderStatsTracker
{
    private readonly double _totalSeconds, _fps;
    private readonly Queue<(double T, double Fraction, long Frame)> _recent = new();

    public RenderStatsTracker(double totalSeconds, double fps)
    {
        _totalSeconds = totalSeconds;
        _fps = fps;
    }

    public RenderStats Update(TimeSpan elapsed, IReadOnlyDictionary<string, string> block)
    {
        double t = elapsed.TotalSeconds;
        long frame = Long(block, "frame");
        double outSeconds = Long(block, "out_time_us") / 1e6;
        if (outSeconds <= 0 && _fps > 0) outSeconds = frame / _fps;
        double f = _totalSeconds > 0 ? Math.Clamp(outSeconds / _totalSeconds, 0, 1) : 0;
        if (block.TryGetValue("progress", out var p) && p == "end") f = 1;

        _recent.Enqueue((t, f, frame));
        while (_recent.Count > 2 && _recent.Peek().T < t - 10) _recent.Dequeue();

        TimeSpan? remaining = null;
        if (f >= 1) remaining = TimeSpan.Zero;
        else if (f > 0.005 && t > 1)
        {
            double overall = t * (1 - f) / f;
            var (t0, f0, _) = _recent.Peek();
            double recentRate = t - t0 >= 3 && f > f0 ? (f - f0) / (t - t0) : 0;
            double estimate = recentRate > 0 ? 0.5 * overall + 0.5 * (1 - f) / recentRate : overall;
            remaining = TimeSpan.FromSeconds(Math.Max(0, estimate));
        }

        double currentFps = 0;
        var window = _recent.Where(x => x.T >= t - 2.5).ToList();
        if (window.Count >= 2 && window[^1].T - window[0].T > 0.4)
            currentFps = (window[^1].Frame - window[0].Frame) / (window[^1].T - window[0].T);

        return new RenderStats
        {
            Fraction = f,
            Frame = frame,
            TotalFrames = _fps > 0 ? (long)Math.Round(_totalSeconds * _fps) : 0,
            OutSeconds = outSeconds,
            TotalSeconds = _totalSeconds,
            AverageFps = t > 0 ? frame / t : 0,
            CurrentFps = currentFps,
            Speed = Num(block, "speed", 'x'),
            SizeBytes = Long(block, "total_size"),
            BitrateKbps = Num(block, "bitrate", "kbits/s"),
            DuplicatedFrames = Long(block, "dup_frames"),
            DroppedFrames = Long(block, "drop_frames"),
            Elapsed = elapsed,
            Remaining = remaining,
        };
    }

    private static long Long(IReadOnlyDictionary<string, string> b, string key) =>
        b.TryGetValue(key, out var v) && long.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? Math.Max(0, x) : 0;

    private static double Num(IReadOnlyDictionary<string, string> b, string key, char trim) => Num(b, key, trim.ToString());

    private static double Num(IReadOnlyDictionary<string, string> b, string key, string unit)
    {
        if (!b.TryGetValue(key, out var v)) return 0;
        v = v.Trim();
        if (v.EndsWith(unit, StringComparison.Ordinal)) v = v[..^unit.Length];
        return double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.IsFinite(x) ? Math.Max(0, x) : 0;
    }
}
