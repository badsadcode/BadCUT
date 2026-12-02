using System.Globalization;
using NoorCut.Core.Model;
using NoorCut.Core.Time;

namespace NoorCut.Export;

/// <summary>
/// Turns an <see cref="AnimatedValue"/> into an FFmpeg expression of time so keyframes render
/// per-frame in the export. Linear/Hold/Smooth map exactly; Bezier is sampled into 8 linear pieces.
/// </summary>
public static class ExprBuilder
{
    public static string Num(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    /// <param name="timeVar">Expression for clip-local time in seconds, e.g. "t" or "(t-2.5)".</param>
    /// <param name="transform">Applied to each value (e.g. unit conversion).</param>
    public static string Build(AnimatedValue v, string timeVar, Func<double, double>? transform = null)
    {
        transform ??= x => x;
        if (!v.IsAnimated) return Num(transform(v.Value));
        var pts = new List<(double T, double V, Interpolation I, Keyframe K)>();
        foreach (var k in v.Keyframes) pts.Add((Flicks.ToSeconds(k.Time), transform(k.Value), k.Interp, k));

        // Expand bezier segments into linear samples.
        var segs = new List<(double T0, double V0, double T1, double V1, Interpolation I)>();
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (a.I == Interpolation.Bezier)
            {
                const int n = 8;
                double prevT = a.T, prevV = a.V;
                for (int s = 1; s <= n; s++)
                {
                    double u = s / (double)n;
                    double e = AnimatedValue.CubicBezierEase(u, a.K.EaseOutX, a.K.EaseOutY, a.K.EaseInX, a.K.EaseInY);
                    double t = a.T + (b.T - a.T) * u, val = a.V + (b.V - a.V) * e;
                    segs.Add((prevT, prevV, t, val, Interpolation.Linear));
                    prevT = t; prevV = val;
                }
            }
            else segs.Add((a.T, a.V, b.T, b.V, a.I));
        }

        string x = timeVar;
        string expr = Num(pts[^1].V);                 // after last key
        for (int i = segs.Count - 1; i >= 0; i--)
        {
            var (t0, v0, t1, v1, interp) = segs[i];
            double dur = Math.Max(1e-9, t1 - t0);
            string u = $"(({x}-{Num(t0)})/{Num(dur)})";
            string seg = interp switch
            {
                Interpolation.Hold => Num(v0),
                Interpolation.Smooth => $"({Num(v0)}+({Num(v1 - v0)})*{u}*{u}*(3-2*{u}))",
                _ => $"({Num(v0)}+({Num(v1 - v0)})*{u})",
            };
            expr = $"if(lt({x},{Num(t1)}),{seg},{expr})";
        }
        return $"if(lt({x},{Num(pts[0].T)}),{Num(pts[0].V)},{expr})";
    }
}
