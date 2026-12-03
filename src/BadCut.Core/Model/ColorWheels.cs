namespace BadCut.Core.Model;

/// <summary>
/// Lift / gamma / gain colour wheels, the grading tool of every serious editor. Each wheel has a puck (a colour push:
/// direction = hue, distance = strength) and a master slider (brightness of that range):
///   • lift moves the shadows (black is lifted or crushed, white stays),
///   • gamma bends the midtones,
///   • gain scales the highlights.
/// Per channel c and 8-bit value v (0..1):  y = clamp(gain_c · (v + lift_c · (1 − v)), 0, 1);  out = y ^ exponent_c.
/// Separable per channel, so the exporter runs it as FFmpeg's lutrgb (the formula written out, rounded to 8-bit) and
/// the GPU shader runs the same numbers: preview = export. One value per clip (no keyframes): lutrgb can't change
/// over time, and an honest "not animatable" beats a preview that disagrees with the file.
/// </summary>
public static class ColorWheels
{
    public enum Wheel { Lift, Gamma, Gain }

    public static string X(Wheel w) => $"wheels.{Key(w)}.x";
    public static string Y(Wheel w) => $"wheels.{Key(w)}.y";
    public static string Master(Wheel w) => $"wheels.{Key(w)}.master";
    private static string Key(Wheel w) => w.ToString().ToLowerInvariant();

    public static readonly Wheel[] All = [Wheel.Lift, Wheel.Gamma, Wheel.Gain];

    public static IEnumerable<string> ParamIdsOf(Wheel w) => [X(w), Y(w), Master(w)];
    public static IEnumerable<string> AllParamIds => All.SelectMany(ParamIdsOf);

    /// <summary>The descriptors (Inspector ranges, persisted ids). Puck x/y: −1..1 on the disc; master −1..1.</summary>
    public static IEnumerable<ParamDescriptor> Descriptors => All.SelectMany(w => new ParamDescriptor[]
    {
        new(X(w), "Colour wheels", $"{w} colour X", 0, -1, 1, "", 0.001) { Animatable = false },
        new(Y(w), "Colour wheels", $"{w} colour Y", 0, -1, 1, "", 0.001) { Animatable = false },
        new(Master(w), "Colour wheels", $"{w}", 0, -1, 1, "", 0.01) { Animatable = false },
    });

    /// <summary>Per-channel numbers: lift (added to the shadows), gain (multiplier), exponent (gamma), for R, G, B.</summary>
    public readonly record struct Numbers(double[] Lift, double[] Gain, double[] Exponent)
    {
        public bool IsNeutral => Lift.All(v => Math.Abs(v) < 1e-9) && Gain.All(v => Math.Abs(v - 1) < 1e-9) && Exponent.All(v => Math.Abs(v - 1) < 1e-9);
    }

    /// <summary>A puck as a colour push per channel: the hue it points at, minus grey (so it shifts colour, not brightness).</summary>
    public static (double R, double G, double B) Push(double x, double y)
    {
        double amount = Math.Min(1, Math.Sqrt(x * x + y * y));
        if (amount < 1e-9) return (0, 0, 0);
        // Hue: red at the right, then (counter-clockwise, as drawn: y points up) yellow, green, cyan, blue, magenta.
        double hue = (Math.Atan2(y, x) * 180 / Math.PI + 360) % 360;
        var (r, g, b) = HueToRgb(hue);
        double mean = (r + g + b) / 3;
        return (amount * (r - mean), amount * (g - mean), amount * (b - mean));
    }

    /// <summary>Fully saturated colour of a hue (0..360°), 0..1 per channel.</summary>
    public static (double R, double G, double B) HueToRgb(double hue)
    {
        double h = (hue % 360 + 360) % 360 / 60, x = 1 - Math.Abs(h % 2 - 1);
        return h switch
        {
            < 1 => (1, x, 0), < 2 => (x, 1, 0), < 3 => (0, 1, x),
            < 4 => (0, x, 1), < 5 => (x, 0, 1), _ => (1, 0, x),
        };
    }

    public static Numbers Compute(Func<string, double> value)
    {
        var lift = new double[3]; var gain = new double[3]; var exponent = new double[3];
        (double, double, double) P(Wheel w) => Push(value(X(w)), value(Y(w)));
        var (lr, lg, lb) = P(Wheel.Lift); var (mr, mg, mb) = P(Wheel.Gamma); var (gr, gg, gb) = P(Wheel.Gain);
        double l = value(Master(Wheel.Lift)), m = value(Master(Wheel.Gamma)), g = value(Master(Wheel.Gain));
        double[] lp = [lr, lg, lb], mp = [mr, mg, mb], gp = [gr, gg, gb];
        for (int c = 0; c < 3; c++)
        {
            lift[c] = 0.2 * (l + lp[c]);
            gain[c] = Math.Max(0, 1 + 0.5 * (g + gp[c]));
            exponent[c] = Math.Pow(2, -0.75 * (m + mp[c]));                  // master up: exponent < 1, brighter midtones
        }
        return new Numbers(lift, gain, exponent);
    }

    /// <summary>The clip's wheels (their values at the clip's start: one value per clip).</summary>
    public static Numbers Of(Clip c) => Compute(id => c.Params.TryGetValue(id, out var v) ? v.Value : 0);

    /// <summary>One channel, as the exporter's lutrgb computes it: 8-bit in, 8-bit out (rounded).</summary>
    public static int Apply(Numbers n, int channel, int v8)
    {
        double v = v8 / 255.0;
        double y = Math.Clamp(n.Gain[channel] * (v + n.Lift[channel] * (1 - v)), 0, 1);
        return (int)Math.Clamp(Math.Round(255 * Math.Pow(y, n.Exponent[channel]), MidpointRounding.AwayFromZero), 0, 255);
    }
}
