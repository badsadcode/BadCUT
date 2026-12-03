using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>
/// Effective fade/crossfade envelope of a clip on its track. Shared by the preview evaluator and the
/// exporter so both produce identical results (Vegas-style: overlapping clips on a track crossfade).
/// </summary>
public readonly record struct ClipEnvelope(long FadeIn, long FadeOut, bool CrossfadeIn, bool CrossfadeOut);

public static class ClipTiming
{
    public static ClipEnvelope GetEnvelope(Track track, Clip clip)
    {
        long xIn = 0, xOut = 0;
        foreach (var other in track.Clips)
        {
            if (other == clip || other.Id == clip.Id) continue;          // by id too: renderers see a copy carrying track effects
            // 'other' starts before 'clip' and overlaps its start -> crossfade in.
            if (other.Start < clip.Start && other.End > clip.Start)
                xIn = Math.Max(xIn, Math.Min(other.End, clip.End) - clip.Start);
            // 'other' starts after 'clip' and overlaps its end -> crossfade out.
            if (other.Start > clip.Start && other.Start < clip.End)
                xOut = Math.Max(xOut, clip.End - other.Start);
        }
        long fadeIn = Math.Max(clip.FadeIn, xIn);
        long fadeOut = Math.Max(clip.FadeOut, xOut);
        // A clip fully overlapped by both neighbours: keep fades from exceeding the duration.
        if (fadeIn + fadeOut > clip.Duration)
        {
            double k = clip.Duration / (double)(fadeIn + fadeOut);
            fadeIn = (long)(fadeIn * k);
            fadeOut = clip.Duration - fadeIn;
        }
        return new ClipEnvelope(fadeIn, fadeOut, xIn > 0, xOut > 0);
    }

    /// <summary>
    /// Fade gain 0..1 for progress u in [0,1] (fade-in; a fade-out uses the mirror). These are FFmpeg afade's curves
    /// (tri, hsin, qsin, ipar, qua, ihsin), so audio exports exactly and video fades are exported with the same formula.
    /// </summary>
    public static double Shape(FadeCurve curve, double u)
    {
        u = Math.Clamp(u, 0, 1);
        return curve switch
        {
            FadeCurve.Linear => u,
            FadeCurve.EqualPower => Math.Sin(u * Math.PI / 2),
            FadeCurve.Fast => 1 - (1 - u) * (1 - u),
            FadeCurve.Slow => u * u,
            FadeCurve.Sharp => 0.318471 * Math.Acos(1 - 2 * u),
            _ => (1 - Math.Cos(u * Math.PI)) / 2,
        };
    }

    /// <summary>FFmpeg afade's name for a curve.</summary>
    public static string AfadeName(FadeCurve c) => c switch
    {
        FadeCurve.Linear => "tri", FadeCurve.EqualPower => "qsin", FadeCurve.Fast => "ipar", FadeCurve.Slow => "qua", FadeCurve.Sharp => "ihsin", _ => "hsin",
    };

    /// <summary>The curves a clip's fades use: crossfades default to a linear dissolve (video) / equal power (audio).</summary>
    public static FadeCurve VideoInCurve(Clip c, ClipEnvelope env) => c.FadeInCurve ?? (env.CrossfadeIn ? FadeCurve.Linear : c.FadeCurve);
    public static FadeCurve VideoOutCurve(Clip c) => c.FadeOutCurve ?? c.FadeCurve;
    public static FadeCurve AudioInCurve(Clip c, ClipEnvelope env) => c.FadeInCurve ?? (env.CrossfadeIn ? FadeCurve.EqualPower : c.FadeCurve);
    public static FadeCurve AudioOutCurve(Clip c, ClipEnvelope env) => c.FadeOutCurve ?? (env.CrossfadeOut ? FadeCurve.EqualPower : c.FadeCurve);

    /// <summary>
    /// Video alpha multiplier from fades. Crossfade-OUT is ignored for video: the outgoing clip stays
    /// opaque underneath while the incoming clip dissolves in on top (a correct dissolve).
    /// </summary>
    public static double VideoFadeFactor(Clip c, ClipEnvelope env, long t)
    {
        long local = t - c.Start;
        double f = 1;
        if (env.FadeIn > 0 && local < env.FadeIn) f *= Shape(VideoInCurve(c, env), (double)local / env.FadeIn);
        long outLen = env.CrossfadeOut ? c.FadeOut : env.FadeOut;
        if (outLen > 0 && local > c.Duration - outLen) f *= Shape(VideoOutCurve(c), (double)(c.Duration - local) / outLen);
        return f;
    }

    /// <summary>Audio gain multiplier from fades; crossfades use equal-power on both sides.</summary>
    public static double AudioFadeFactor(Clip c, ClipEnvelope env, long t)
    {
        long local = t - c.Start;
        double f = 1;
        if (env.FadeIn > 0 && local < env.FadeIn) f *= Shape(AudioInCurve(c, env), (double)local / env.FadeIn);
        if (env.FadeOut > 0 && local > c.Duration - env.FadeOut) f *= Shape(AudioOutCurve(c, env), (double)(c.Duration - local) / env.FadeOut);
        return f;
    }
}
