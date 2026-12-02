namespace NoorCut.Core.Model;

public enum Interpolation { Linear, Hold, Smooth, Bezier }

/// <summary>
/// A keyframe at a clip-relative time. <see cref="Interp"/> describes the segment that
/// STARTS at this keyframe. Bezier uses CSS-style easing handles in [0,1].
/// </summary>
public sealed class Keyframe
{
    public long Time { get; set; }
    public double Value { get; set; }
    public Interpolation Interp { get; set; } = Interpolation.Linear;
    public double EaseOutX { get; set; } = 0.33;
    public double EaseOutY { get; set; } = 0.0;
    public double EaseInX { get; set; } = 0.67;
    public double EaseInY { get; set; } = 1.0;

    public Keyframe Clone() => (Keyframe)MemberwiseClone();
}

/// <summary>A parameter that is either constant (<see cref="Value"/>) or keyframed.</summary>
public sealed class AnimatedValue
{
    public double Value { get; set; }
    public List<Keyframe> Keyframes { get; set; } = [];

    public AnimatedValue() { }
    public AnimatedValue(double value) => Value = value;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsAnimated => Keyframes.Count > 0;

    public AnimatedValue Clone() => new() { Value = Value, Keyframes = Keyframes.Select(k => k.Clone()).ToList() };

    /// <summary>Deterministic evaluation at a clip-relative time (flicks). Clamps outside the keyed range.</summary>
    public double Evaluate(long t)
    {
        var k = Keyframes;
        if (k.Count == 0) return Value;
        if (t <= k[0].Time) return k[0].Value;
        if (t >= k[^1].Time) return k[^1].Value;
        int i = FindSegment(t);
        var a = k[i];
        var b = k[i + 1];
        double u = (double)(t - a.Time) / (b.Time - a.Time);
        return a.Interp switch
        {
            Interpolation.Hold => a.Value,
            Interpolation.Linear => Lerp(a.Value, b.Value, u),
            Interpolation.Smooth => Lerp(a.Value, b.Value, u * u * (3 - 2 * u)),
            Interpolation.Bezier => Lerp(a.Value, b.Value, CubicBezierEase(u, a.EaseOutX, a.EaseOutY, a.EaseInX, a.EaseInY)),
            _ => a.Value,
        };
    }

    private int FindSegment(long t)
    {
        int lo = 0, hi = Keyframes.Count - 2;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (Keyframes[mid].Time <= t) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Adds or replaces the keyframe at <paramref name="t"/>, keeping the list sorted.</summary>
    public Keyframe SetKeyframe(long t, double value, Interpolation interp = Interpolation.Linear)
    {
        var existing = Keyframes.FirstOrDefault(k => k.Time == t);
        if (existing != null) { existing.Value = value; return existing; }
        var kf = new Keyframe { Time = t, Value = value, Interp = interp };
        int idx = Keyframes.FindIndex(k => k.Time > t);
        if (idx < 0) Keyframes.Add(kf); else Keyframes.Insert(idx, kf);
        return kf;
    }

    public void ShiftKeyframes(long delta)
    {
        foreach (var k in Keyframes) k.Time += delta;
    }

    private static double Lerp(double a, double b, double u) => a + (b - a) * u;

    /// <summary>CSS cubic-bezier(x1,y1,x2,y2) easing: solve x(s)=u by Newton + bisection, return y(s).</summary>
    public static double CubicBezierEase(double u, double x1, double y1, double x2, double y2)
    {
        x1 = Math.Clamp(x1, 0, 1);
        x2 = Math.Clamp(x2, 0, 1);
        static double Curve(double s, double p1, double p2) =>
            3 * (1 - s) * (1 - s) * s * p1 + 3 * (1 - s) * s * s * p2 + s * s * s;
        double lo = 0, hi = 1, s = u;
        for (int i = 0; i < 24; i++)
        {
            double x = Curve(s, x1, x2);
            if (Math.Abs(x - u) < 1e-7) break;
            if (x < u) lo = s; else hi = s;
            s = (lo + hi) / 2;
        }
        return Curve(s, y1, y2);
    }
}
