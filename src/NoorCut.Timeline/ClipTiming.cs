using NoorCut.Core.Model;

namespace NoorCut.Timeline;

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
            if (other == clip) continue;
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

    /// <summary>Fade gain shape 0..1 for progress u in [0,1].</summary>
    public static double Shape(FadeCurve curve, double u)
    {
        u = Math.Clamp(u, 0, 1);
        return curve switch
        {
            FadeCurve.Linear => u,
            FadeCurve.EqualPower => Math.Sin(u * Math.PI / 2),
            _ => u * u * (3 - 2 * u),
        };
    }

    /// <summary>
    /// Video alpha multiplier from fades. Crossfade-OUT is ignored for video: the outgoing clip stays
    /// opaque underneath while the incoming clip dissolves in on top (a correct dissolve).
    /// </summary>
    public static double VideoFadeFactor(Clip c, ClipEnvelope env, long t)
    {
        long local = t - c.Start;
        double f = 1;
        if (env.FadeIn > 0 && local < env.FadeIn) f *= Shape(env.CrossfadeIn ? FadeCurve.Linear : c.FadeCurve, (double)local / env.FadeIn);
        long outLen = env.CrossfadeOut ? c.FadeOut : env.FadeOut;
        if (outLen > 0 && local > c.Duration - outLen) f *= Shape(c.FadeCurve, (double)(c.Duration - local) / outLen);
        return f;
    }

    /// <summary>Audio gain multiplier from fades; crossfades use equal-power on both sides.</summary>
    public static double AudioFadeFactor(Clip c, ClipEnvelope env, long t)
    {
        long local = t - c.Start;
        double f = 1;
        if (env.FadeIn > 0 && local < env.FadeIn) f *= Shape(env.CrossfadeIn ? FadeCurve.EqualPower : c.FadeCurve, (double)local / env.FadeIn);
        if (env.FadeOut > 0 && local > c.Duration - env.FadeOut) f *= Shape(env.CrossfadeOut ? FadeCurve.EqualPower : c.FadeCurve, (double)(c.Duration - local) / env.FadeOut);
        return f;
    }
}
