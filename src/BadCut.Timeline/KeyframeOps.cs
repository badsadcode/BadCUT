using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>
/// Keyframe editing for a GROUP of parameters that move together (Pan/Crop's four edges, a transform, a colour…),
/// as the keyframe lane does it, Vegas-style:
///   • not animated yet: editing changes the constant value;
///   • animated: editing sets (or updates) a keyframe at the cursor, for every parameter of the group;
///   • the first keyframe added after the start also pins the start, so the move begins where the clip was.
/// Times are clip-local flicks. Pure model code: tested without UI.
/// </summary>
public static class KeyframeOps
{
    public static bool IsAnimated(Clip c, IEnumerable<string> ids) => ids.Any(id => c.Params.TryGetValue(id, out var v) && v.IsAnimated);

    /// <summary>Every keyframe time of the group, sorted.</summary>
    public static List<long> Times(Clip c, IEnumerable<string> ids) =>
        ids.SelectMany(id => c.Params.TryGetValue(id, out var v) ? v.Keyframes.Select(k => k.Time) : []).Distinct().Order().ToList();

    /// <summary>Sets a group's values at the cursor: keyframes when the group is animated, constants otherwise.</summary>
    public static void SetValues(Clip c, long local, IReadOnlyDictionary<string, double> values)
    {
        bool animated = IsAnimated(c, values.Keys);
        foreach (var (id, v) in values)
        {
            var p = c.GetOrCreateParam(id);
            if (animated) p.SetKeyframe(Clamp(c, local), v, Interp(c, values.Keys, local));
            else p.Value = v;
        }
    }

    /// <summary>Adds a keyframe for the whole group at the cursor, holding the values the group has there now.</summary>
    public static void AddKeyframe(Clip c, IReadOnlyCollection<string> ids, long local)
    {
        local = Clamp(c, local);
        bool animated = IsAnimated(c, ids);
        var interp = Interp(c, ids, local);
        foreach (var id in ids)
        {
            var p = c.GetOrCreateParam(id);
            double now = p.Evaluate(local);
            if (!animated && local > 0) p.SetKeyframe(0, p.Value, interp);   // pin the start
            p.SetKeyframe(local, now, interp);
        }
    }

    /// <summary>Removes the group's keyframes at <paramref name="local"/>; a parameter left with none keeps its value there.</summary>
    public static bool DeleteKeyframe(Clip c, IEnumerable<string> ids, long local)
    {
        bool any = false;
        foreach (var id in ids)
        {
            if (!c.Params.TryGetValue(id, out var p)) continue;
            double v = p.Evaluate(local);
            if (p.Keyframes.RemoveAll(k => k.Time == local) > 0) any = true;
            if (p.Keyframes.Count == 0) p.Value = v;
        }
        return any;
    }

    /// <summary>Removes all of the group's keyframes, keeping the values at <paramref name="local"/>.</summary>
    public static void ClearKeyframes(Clip c, IEnumerable<string> ids, long local)
    {
        foreach (var id in ids)
        {
            if (!c.Params.TryGetValue(id, out var p) || !p.IsAnimated) continue;
            p.Value = p.Evaluate(local);
            p.Keyframes.Clear();
        }
    }

    /// <summary>
    /// Moves the group's keyframes at <paramref name="from"/> to <paramref name="to"/> (clamped to the clip, never onto
    /// another keyframe of the group). Returns where they landed.
    /// </summary>
    public static long MoveKeyframe(Clip c, IReadOnlyCollection<string> ids, long from, long to)
    {
        to = Clamp(c, to);
        var others = Times(c, ids).Where(t => t != from).ToHashSet();
        if (others.Contains(to)) return from;
        foreach (var id in ids)
        {
            if (!c.Params.TryGetValue(id, out var p)) continue;
            foreach (var k in p.Keyframes.Where(k => k.Time == from)) k.Time = to;
            p.Keyframes.Sort((a, b) => a.Time.CompareTo(b.Time));
        }
        return to;
    }

    /// <summary>Sets how the group moves from the keyframe at <paramref name="local"/> to the next one.</summary>
    public static void SetInterpolation(Clip c, IEnumerable<string> ids, long local, Interpolation interp)
    {
        foreach (var id in ids)
            if (c.Params.TryGetValue(id, out var p))
                foreach (var k in p.Keyframes.Where(k => k.Time == local)) k.Interp = interp;
    }

    public static long? Previous(Clip c, IEnumerable<string> ids, long local) => Times(c, ids).Where(t => t < local).Cast<long?>().LastOrDefault();
    public static long? Next(Clip c, IEnumerable<string> ids, long local) => Times(c, ids).Where(t => t > local).Cast<long?>().FirstOrDefault();

    private static long Clamp(Clip c, long local) => Math.Clamp(local, 0, Math.Max(0, c.Duration));

    /// <summary>A new keyframe moves like the one before it (Linear when there's none).</summary>
    private static Interpolation Interp(Clip c, IEnumerable<string> ids, long local)
    {
        foreach (var id in ids)
            if (c.Params.TryGetValue(id, out var p) && p.Keyframes.LastOrDefault(k => k.Time <= local) is { } k) return k.Interp;
        return Interpolation.Linear;
    }
}
