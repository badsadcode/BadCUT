using NoorCut.Core.Model;
using NoorCut.Core.Time;

namespace NoorCut.Timeline;

[Flags]
public enum SnapTargets { None = 0, Frames = 1, ClipEdges = 2, Markers = 4, Playhead = 8, All = 15 }

public static class Snapping
{
    /// <summary>Collects candidate snap points (excluding the clips being dragged).</summary>
    public static List<long> Candidates(Sequence seq, SnapTargets targets, long playhead, ISet<Clip>? exclude = null)
    {
        var pts = new List<long> { 0 };
        if (targets.HasFlag(SnapTargets.ClipEdges))
            foreach (var c in seq.AllClips)
                if (exclude == null || !exclude.Contains(c)) { pts.Add(c.Start); pts.Add(c.End); }
        if (targets.HasFlag(SnapTargets.Markers))
        {
            pts.AddRange(seq.Markers.Select(m => m.Position));
            foreach (var r in seq.Regions) { pts.Add(r.Start); pts.Add(r.End); }
        }
        if (targets.HasFlag(SnapTargets.Playhead)) pts.Add(playhead);
        pts.Sort();
        return pts;
    }

    /// <summary>
    /// Snaps <paramref name="t"/> to the closest candidate within <paramref name="threshold"/>,
    /// else (if enabled) to the nearest frame boundary. Returns the snapped time and whether a
    /// non-frame target was hit (so the UI can draw a snap line).
    /// </summary>
    public static (long Time, bool Hit) Snap(long t, IReadOnlyList<long> candidates, long threshold, SnapTargets targets, Rational fps)
    {
        long best = t, bestDist = threshold + 1;
        foreach (var c in candidates)
        {
            long d = Math.Abs(c - t);
            if (d < bestDist) { bestDist = d; best = c; }
        }
        if (bestDist <= threshold) return (best, true);
        return targets.HasFlag(SnapTargets.Frames) ? (FrameRates.SnapToFrame(t, fps), false) : (t, false);
    }
}
