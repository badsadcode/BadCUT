namespace BadCut.Core.Model;

/// <summary>One effect on a clip (Vegas: an Event FX). Its settings live in the clip's <see cref="Clip.Params"/>.</summary>
public sealed class EffectInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Which effect: an <see cref="EffectType.Id"/> ("blur", "sharpen", …).</summary>
    public string Type { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>The clip-param id of one of this effect's settings: "fx:&lt;type&gt;:&lt;instance&gt;:&lt;key&gt;".</summary>
    public string ParamId(string key) => Effects.ParamId(Type, Id, key);

    public EffectInstance Clone() => (EffectInstance)MemberwiseClone();
}

/// <summary>An effect kind and its settings (each one an ordinary, keyframeable clip parameter).</summary>
public sealed record EffectType(string Id, string Name, string Description, IReadOnlyList<ParamDescriptor> Params);

/// <summary>
/// The effects pack (BadFX). Effects run on the clip's picture after Pan/Crop and Fit/Fill, before transform and
/// colour grading, in list order, identically in the GPU preview and the export (each effect is tested both ways).
/// Settings are clip parameters with ids "fx:&lt;type&gt;:&lt;instance&gt;:&lt;key&gt;", so keyframes, the keyframe lane, undo
/// and the Inspector's slider rows work on them like on any other setting. Sizes are in pixels of a 1080-line frame,
/// so an effect looks the same at any export or preview size.
/// </summary>
public static class Effects
{
    public const string Blur = "blur";

    public static readonly IReadOnlyList<EffectType> All =
    [
        new(Blur, "Gaussian blur", "Softens the picture. Animate it to blur in or out.",
        [
            new("amount", "Effects", "Blur radius", 8, 0, 60, "px", 0.5),
        ]),
    ];

    public static EffectType? Find(string type) => All.FirstOrDefault(t => t.Id == type);

    public static string ParamId(string type, Guid instance, string key) => $"fx:{type}:{instance:N}:{key}";

    /// <summary>The descriptor for an effect parameter id (its id set to the full param id), or null.</summary>
    public static ParamDescriptor? Describe(string paramId)
    {
        var parts = paramId.Split(':');
        if (parts.Length != 4 || parts[0] != "fx" || Find(parts[1]) is not { } type) return null;
        return type.Params.FirstOrDefault(p => p.Id == parts[3]) is { } d ? d with { Id = paramId } : null;
    }

    /// <summary>Adds an effect at the end of the clip's chain, with its default settings.</summary>
    public static EffectInstance Add(Clip clip, string type)
    {
        var t = Find(type) ?? throw new ArgumentException($"Unknown effect '{type}'.", nameof(type));
        var fx = new EffectInstance { Type = t.Id };
        clip.Effects.Add(fx);
        foreach (var p in t.Params) clip.Params[fx.ParamId(p.Id)] = new AnimatedValue(p.Default);
        return fx;
    }

    /// <summary>Removes an effect and its settings (keyframes included).</summary>
    public static void Remove(Clip clip, Guid instance)
    {
        var fx = clip.Effects.FirstOrDefault(e => e.Id == instance);
        if (fx == null) return;
        clip.Effects.Remove(fx);
        foreach (var key in clip.Params.Keys.Where(k => k.StartsWith($"fx:{fx.Type}:{fx.Id:N}:", StringComparison.Ordinal)).ToList()) clip.Params.Remove(key);
    }

    /// <summary>Moves an effect earlier (-1) or later (+1) in the chain.</summary>
    public static void Move(Clip clip, Guid instance, int by)
    {
        int i = clip.Effects.FindIndex(e => e.Id == instance), j = i + by;
        if (i < 0 || j < 0 || j >= clip.Effects.Count) return;
        (clip.Effects[i], clip.Effects[j]) = (clip.Effects[j], clip.Effects[i]);
    }

    /// <summary>The value of one of an effect's settings at timeline time <paramref name="t"/>.</summary>
    public static double Value(Clip clip, EffectInstance fx, string key, long t)
    {
        string id = fx.ParamId(key);
        return clip.Params.TryGetValue(id, out var v) ? v.Evaluate(t - clip.Start) : Describe(id)?.Default ?? 0;
    }

    /// <summary>True when the effect changes nothing (so the GPU and the exporter can skip it).</summary>
    public static bool IsNeutral(Clip clip, EffectInstance fx)
    {
        if (!fx.Enabled) return true;
        return fx.Type switch
        {
            Blur => clip.Params.TryGetValue(fx.ParamId("amount"), out var a) && !a.IsAnimated && a.Value <= 0.01,
            _ => false,
        };
    }

    /// <summary>The clip's effects that do something, in order.</summary>
    public static IEnumerable<EffectInstance> Active(Clip clip) =>
        clip.Kind == ClipKind.Media ? clip.Effects.Where(e => Find(e.Type) != null && !IsNeutral(clip, e)) : [];
}
