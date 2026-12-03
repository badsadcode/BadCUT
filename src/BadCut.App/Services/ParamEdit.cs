using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.App.Services;

/// <summary>Setting a clip parameter "at the playhead": a keyframe there when the parameter is animated, else its value.</summary>
public static class ParamEdit
{
    public static void Set(Project p, Clip c, string paramId, double v, long playhead)
    {
        var av = c.GetOrCreateParam(paramId);
        bool animatable = ParamIds.Find(paramId)?.Animatable ?? true;
        if (av.IsAnimated && animatable)
        {
            long local = Math.Clamp(FrameRates.SnapToFrame(playhead, p.Settings.FrameRate), c.Start, c.End) - c.Start;
            var existing = av.Keyframes.FirstOrDefault(k => k.Time == local);
            if (existing != null) existing.Value = v; else av.SetKeyframe(local, v, Interpolation.Smooth);
        }
        else
        {
            av.Value = v;
        }
    }
}
