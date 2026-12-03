using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>
/// Track effects (Vegas's "track FX"): effects set once on a video track and applied to every video clip on it, after
/// the clip's own effects. They are stored on <see cref="Track.FxHost"/>, a hidden clip that starts at 0 (so its
/// keyframes are in timeline time). Whenever the timeline is evaluated (GPU preview, live playback, export) each clip
/// is seen WITH its track's effects, via <see cref="Apply"/>: one place, so preview and export can't disagree.
/// They run on each clip's picture, like the clip's own effects: on full-frame footage that's the same as running them
/// on the whole track; on a picture-in-picture clip a vignette or a shake follows the clip, not the frame.
/// Media clips only (titles and solids don't run effects).
/// </summary>
public static class TrackEffects
{
    /// <summary>The track's effect holder, made on first use.</summary>
    public static Clip Host(Track track) =>
        track.FxHost ??= new Clip { Kind = ClipKind.Media, Name = $"{track.Name} effects", Start = 0, Duration = long.MaxValue / 4 };

    public static bool Has(Track track) => track.FxHost is { Effects.Count: > 0 };

    /// <summary>
    /// The clip as the renderers should see it: its own effects, then the track's (keyframes moved from timeline time
    /// into the clip's own time). The same clip object when the track has none.
    /// </summary>
    public static Clip Apply(Track track, Clip c)
    {
        if (c.Kind != ClipKind.Media || track.FxHost is not { Effects.Count: > 0 } host) return c;
        var merged = c.CloneWithNewId();
        merged.Id = c.Id;                                       // the same clip (caches, names and links key on the id)
        foreach (var fx in host.Effects)
        {
            merged.Effects.Add(fx.Clone());
            string prefix = Effects.ParamId(fx.Type, fx.Id, "");
            foreach (var (id, value) in host.Params.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var v = value.Clone();
                foreach (var k in v.Keyframes) k.Time -= c.Start;
                merged.Params[id] = v;
            }
        }
        return merged;
    }
}
