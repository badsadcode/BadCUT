namespace NoorCut.Core.Time;

/// <summary>
/// All timeline positions/durations are integer "flicks" (1/705,600,000 s).
/// That unit divides every common frame duration exactly — including the NTSC
/// rates 23.976 (24000/1001), 29.97 and 59.94 — and both 44.1 kHz and 48 kHz
/// sample periods, so cuts never drift by accumulated floating point error.
/// </summary>
public static class Flicks
{
    public const long PerSecond = 705_600_000;

    public static long FromSeconds(double seconds) => (long)Math.Round(seconds * PerSecond, MidpointRounding.AwayFromZero);

    public static double ToSeconds(long flicks) => flicks / (double)PerSecond;

    /// <summary>Converts a stream PTS in a given timebase (e.g. 1/90000) to flicks, rounding to nearest.</summary>
    public static long FromTimebase(long pts, Rational timebase) =>
        RoundDiv((Int128)pts * timebase.Num * PerSecond, timebase.Den);

    /// <summary>Converts flicks to a stream timebase, rounding to nearest.</summary>
    public static long ToTimebase(long flicks, Rational timebase) =>
        RoundDiv((Int128)flicks * timebase.Den, (Int128)timebase.Num * PerSecond);

    /// <summary>Sample index -> flicks. Exact for 8k/11.025k/16k/22.05k/32k/44.1k/48k/88.2k/96k.</summary>
    public static long FromSamples(long sample, int sampleRate) => RoundDiv((Int128)sample * PerSecond, sampleRate);

    /// <summary>Flicks -> the sample index at or before that time (floor). Defines the audio boundary rule.</summary>
    public static long ToSamplesFloor(long flicks, int sampleRate) => FloorDiv((Int128)flicks * sampleRate, PerSecond);

    public static long RoundDiv(Int128 n, Int128 d)
    {
        if (d < 0) { n = -n; d = -d; }
        Int128 q = n >= 0 ? (n + d / 2) / d : -((-n + d / 2) / d);
        return (long)q;
    }

    public static long FloorDiv(Int128 n, Int128 d)
    {
        if (d < 0) { n = -n; d = -d; }
        Int128 q = n / d;
        if (n % d != 0 && n < 0) q -= 1;
        return (long)q;
    }
}
