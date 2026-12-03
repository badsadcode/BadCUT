using System.Globalization;
using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.Timeline;

public enum TitleIn { None, Fade, SlideUp, SlideFromLeft, Pop, Typewriter }
public enum TitleOut { None, Fade, SlideDown, SlideToRight, PopOut }

/// <summary>
/// Title animations as ordinary keyframes and fades (so they stay editable on the keyframe lane and export exactly):
/// slides move Position, pops scale, typewriter reveals letters (the "title.reveal" parameter), fades use the clip's
/// fade handles. Applying again replaces the earlier animation.
/// </summary>
public static class TitleAnimations
{
    /// <summary>Letters typed so far for a reveal of <paramref name="percent"/> (line breaks don't count).</summary>
    public static int VisibleCount(string text, double percent)
    {
        int total = TextElements(text);
        return (int)Math.Round(total * Math.Clamp(percent, 0, 100) / 100.0);
    }

    public static int TextElements(string text)
    {
        int n = 0;
        var e = StringInfo.GetTextElementEnumerator(text ?? "");
        while (e.MoveNext()) if (e.GetTextElement() is not ("\n" or "\r" or "\r\n")) n++;
        return n;
    }

    /// <summary>How many letters a title clip shows at timeline time <paramref name="t"/> (-1 = all, no typewriter).</summary>
    public static int VisibleAt(Clip c, long t) =>
        c.Kind == ClipKind.Title && c.Title != null && c.Params.TryGetValue(ParamIds.TitleReveal, out var r)
            ? VisibleCount(c.Title.Text, r.Evaluate(t - c.Start))
            : -1;

    public static void Apply(Clip c, ProjectSettings settings, TitleIn @in, TitleOut @out, double inSeconds, double outSeconds)
    {
        long d = c.Duration, a = Math.Min(Flicks.FromSeconds(inSeconds), d / 2), b = Math.Min(Flicks.FromSeconds(outSeconds), d / 2);
        foreach (var id in new[] { ParamIds.PositionX, ParamIds.PositionY, ParamIds.Scale, ParamIds.TitleReveal })
            if (c.Params.TryGetValue(id, out var v)) { v.Keyframes.Clear(); if (id == ParamIds.TitleReveal) c.Params.Remove(id); }
        c.FadeIn = 0; c.FadeOut = 0;

        AnimatedValue P(string id) => c.GetOrCreateParam(id);
        double baseX = c.Params.TryGetValue(ParamIds.PositionX, out var px) ? px.Value : 0;
        double baseY = c.Params.TryGetValue(ParamIds.PositionY, out var py) ? py.Value : 0;
        double baseS = c.Params.TryGetValue(ParamIds.Scale, out var ps) ? ps.Value : 100;
        double slideY = settings.Height * 0.08, slideX = settings.Width * 0.35;

        switch (@in)
        {
            case TitleIn.Fade: c.FadeIn = a; break;
            case TitleIn.SlideUp:
                c.FadeIn = a;
                P(ParamIds.PositionY).SetKeyframe(0, baseY + slideY, Interpolation.Smooth);
                P(ParamIds.PositionY).SetKeyframe(a, baseY, Interpolation.Linear);
                break;
            case TitleIn.SlideFromLeft:
                c.FadeIn = a / 2;
                P(ParamIds.PositionX).SetKeyframe(0, baseX - slideX, Interpolation.Smooth);
                P(ParamIds.PositionX).SetKeyframe(a, baseX, Interpolation.Linear);
                break;
            case TitleIn.Pop:
                c.FadeIn = a / 2;
                P(ParamIds.Scale).SetKeyframe(0, baseS * 0.6, Interpolation.Smooth);
                P(ParamIds.Scale).SetKeyframe(a * 7 / 10, baseS * 1.06, Interpolation.Smooth);
                P(ParamIds.Scale).SetKeyframe(a, baseS, Interpolation.Linear);
                break;
            case TitleIn.Typewriter:
                P(ParamIds.TitleReveal).SetKeyframe(0, 0, Interpolation.Linear);
                P(ParamIds.TitleReveal).SetKeyframe(a, 100, Interpolation.Linear);
                break;
        }
        switch (@out)
        {
            case TitleOut.Fade: c.FadeOut = b; break;
            case TitleOut.SlideDown:
                c.FadeOut = b;
                P(ParamIds.PositionY).SetKeyframe(d - b, baseY, Interpolation.Smooth);
                P(ParamIds.PositionY).SetKeyframe(d, baseY + slideY, Interpolation.Linear);
                break;
            case TitleOut.SlideToRight:
                c.FadeOut = b / 2;
                P(ParamIds.PositionX).SetKeyframe(d - b, baseX, Interpolation.Smooth);
                P(ParamIds.PositionX).SetKeyframe(d, baseX + slideX, Interpolation.Linear);
                break;
            case TitleOut.PopOut:
                c.FadeOut = b / 2;
                P(ParamIds.Scale).SetKeyframe(d - b, baseS, Interpolation.Smooth);
                P(ParamIds.Scale).SetKeyframe(d - b * 7 / 10, baseS * 1.06, Interpolation.Smooth);
                P(ParamIds.Scale).SetKeyframe(d, baseS * 0.6, Interpolation.Linear);
                break;
        }
        // A parameter left with one keyframe (in-only or out-only) needs its rest value pinned on the other side.
        foreach (var id in new[] { ParamIds.PositionX, ParamIds.PositionY, ParamIds.Scale })
            if (c.Params.TryGetValue(id, out var v) && v.Keyframes.Count > 0)
            {
                double rest = id == ParamIds.PositionX ? baseX : id == ParamIds.PositionY ? baseY : baseS;
                if (v.Keyframes[^1].Time < d) v.SetKeyframe(d, rest);
                if (v.Keyframes[0].Time > 0) v.SetKeyframe(0, rest);
            }
    }
}
