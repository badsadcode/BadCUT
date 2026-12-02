namespace NoorCut.Core.Time;

/// <summary>Frame <-> flick conversions for a rational frame rate (frames per second).</summary>
public static class FrameRates
{
    public static readonly Rational Fps23_976 = new(24000, 1001);
    public static readonly Rational Fps24 = new(24, 1);
    public static readonly Rational Fps25 = new(25, 1);
    public static readonly Rational Fps29_97 = new(30000, 1001);
    public static readonly Rational Fps30 = new(30, 1);
    public static readonly Rational Fps50 = new(50, 1);
    public static readonly Rational Fps59_94 = new(60000, 1001);
    public static readonly Rational Fps60 = new(60, 1);

    public static readonly Rational[] Common = [Fps23_976, Fps24, Fps25, Fps29_97, Fps30, Fps50, Fps59_94, Fps60, new(120, 1)];

    /// <summary>Snaps decimal rates like 29.97 to 30000/1001; otherwise keeps 1/1000 precision.</summary>
    public static Rational FromApproximate(double fps)
    {
        foreach (var r in Common)
            if (Math.Abs(r.ToDouble() - fps) < 0.002) return r;
        return new Rational((long)Math.Round(fps * 1000), 1000);
    }

    /// <summary>Start time (flicks) of frame <paramref name="frame"/>. Exact for all common rates.</summary>
    public static long FrameToFlicks(long frame, Rational fps) =>
        Flicks.RoundDiv((Int128)frame * Flicks.PerSecond * fps.Den, fps.Num);

    /// <summary>The frame that is being displayed at time <paramref name="flicks"/> (floor semantics).</summary>
    public static long FlicksToFrame(long flicks, Rational fps) =>
        Flicks.FloorDiv((Int128)flicks * fps.Num, (Int128)Flicks.PerSecond * fps.Den);

    /// <summary>The nearest frame boundary to <paramref name="flicks"/>.</summary>
    public static long SnapToFrame(long flicks, Rational fps)
    {
        long f = Flicks.RoundDiv((Int128)flicks * fps.Num, (Int128)Flicks.PerSecond * fps.Den);
        return FrameToFlicks(f, fps);
    }

    public static long FrameDuration(Rational fps) => FrameToFlicks(1, fps);

    public static string Describe(Rational fps) => fps.Den == 1 ? $"{fps.Num} fps" : $"{fps.ToDouble():0.###} fps";
}
