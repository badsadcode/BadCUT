namespace BadCut.Core.Model;

/// <summary>One effect on a clip (Vegas: an Event FX). Its settings live in the clip's <see cref="Clip.Params"/>.</summary>
public sealed class EffectInstance
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Which effect: an <see cref="EffectType.Id"/> ("blur", "sharpen", …).</summary>
    public string Type { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>A file the effect uses (LUT: the .cube file).</summary>
    public string? File { get; set; }

    /// <summary>The clip-param id of one of this effect's settings: "fx:&lt;type&gt;:&lt;instance&gt;:&lt;key&gt;".</summary>
    public string ParamId(string key) => Effects.ParamId(Type, Id, key);

    public EffectInstance Clone() => (EffectInstance)MemberwiseClone();
}

/// <summary>An effect kind and its settings (each one an ordinary, keyframeable clip parameter).</summary>
public sealed record EffectType(string Id, string Name, string Description, IReadOnlyList<ParamDescriptor> Params)
{
    /// <summary>An audio effect (runs in the mixer and the exporter's audio graph, on audio clips and tracks).</summary>
    public bool Audio { get; init; }
}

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
    public const string Sharpen = "sharpen";
    public const string Vignette = "vignette";
    public const string Shake = "shake";
    public const string Lut = "lut";
    public const string Glow = "glow";
    public const string Eq = "eq";
    public const string Compressor = "compressor";
    public const string Gate = "gate";

    public static readonly IReadOnlyList<EffectType> All =
    [
        new(Blur, "Gaussian blur", "Softens the picture. Animate it to blur in or out.",
        [
            new("amount", "Effects", "Blur radius", 8, 0, 60, "px", 0.5),
        ]),
        new(Sharpen, "Sharpen", "Crisper edges and detail (unsharp mask). Small amounts look best.",
        [
            new("amount", "Effects", "Amount", 0.8, 0, 3, "", 0.05),
            new("radius", "Effects", "Radius", 1.5, 0.3, 6, "px", 0.1),
        ]),
        new(Vignette, "Vignette", "Darkens the edges to pull the eye to the middle.",
        [
            new("amount", "Effects", "Amount", 0.5, 0, 1, "", 0.01),
            new("size", "Effects", "Size", 0.75, 0.1, 1.5, "", 0.01) { Animatable = false },
            new("softness", "Effects", "Softness", 0.6, 0.05, 1.5, "", 0.01) { Animatable = false },
        ]),
        new(Lut, "LUT (colour look)", "Applies a .cube colour lookup table (film looks, camera log to Rec.709…).",
        [
            new("strength", "Effects", "Strength", 1, 0, 1, "", 0.01),
        ]),
        new(Glow, "Glow", "Bright parts bloom softly into their surroundings.",
        [
            new("amount", "Effects", "Amount", 0.6, 0, 1, "", 0.01),
            new("radius", "Effects", "Radius", 18, 1, 60, "px", 0.5),
            new("threshold", "Effects", "Threshold", 0.65, 0, 0.95, "", 0.01) { Animatable = false },
        ]),
        new(Shake, "Camera shake", "Hand-held wobble, impacts, earthquakes. Animate the amount for a hit.",
        [
            new("amount", "Effects", "Amount", 10, 0, 120, "px", 0.5),
            new("speed", "Effects", "Speed", 2, 0.2, 12, "Hz", 0.1) { Animatable = false },
        ]),

        // ---- audio (one value per clip: FFmpeg's filters take fixed settings; see BadCut.Timeline.AudioEffects)
        new(Eq, "EQ", "Shape the sound: cut rumble, warm up or thin out the bass, bring a voice forward, add air.",
        [
            new("lowcut", "Effects", "Low cut", 0, 0, 300, "Hz", 5) { Animatable = false },
            new("bass", "Effects", "Bass (100 Hz)", 0, -15, 15, "dB", 0.5) { Animatable = false },
            new("mid", "Effects", "Mid", 0, -15, 15, "dB", 0.5) { Animatable = false },
            new("midfreq", "Effects", "Mid frequency", 1500, 200, 6000, "Hz", 50) { Animatable = false },
            new("treble", "Effects", "Treble (8 kHz)", 0, -15, 15, "dB", 0.5) { Animatable = false },
        ]) { Audio = true },
        new(Compressor, "Compressor", "Evens out loud and quiet parts: steadier voices, punchier music.",
        [
            new("threshold", "Effects", "Threshold", -18, -60, 0, "dB", 0.5) { Animatable = false },
            new("ratio", "Effects", "Ratio", 3, 1, 20, ":1", 0.1) { Animatable = false },
            new("attack", "Effects", "Attack", 20, 0.1, 200, "ms", 0.5) { Animatable = false },
            new("release", "Effects", "Release", 250, 10, 2000, "ms", 5) { Animatable = false },
            new("makeup", "Effects", "Make-up gain", 0, 0, 24, "dB", 0.5) { Animatable = false },
        ]) { Audio = true },
        new(Gate, "Noise gate", "Turns the sound down between words, so background hum and breathing disappear.",
        [
            new("threshold", "Effects", "Threshold", -45, -80, 0, "dB", 0.5) { Animatable = false },
            new("reduction", "Effects", "Reduction", -30, -60, 0, "dB", 0.5) { Animatable = false },
            new("attack", "Effects", "Attack", 10, 0.1, 200, "ms", 0.5) { Animatable = false },
            new("release", "Effects", "Release", 200, 10, 2000, "ms", 5) { Animatable = false },
        ]) { Audio = true },
    ];

    public static bool IsAudio(string type) => Find(type)?.Audio == true;

    // ------------------------------------------------------------------ shared maths (GPU and export use these)

    /// <summary>Camera shake's three sine waves: relative frequencies and weights (sum of weights = 1).</summary>
    public static readonly double[] ShakeFrequencies = [1.0, 2.37, 5.13], ShakeWeights = [0.6, 0.3, 0.1];

    /// <summary>The wave phases for one shake effect (from its id, so each shake wobbles its own way): X then Y.</summary>
    public static (double[] X, double[] Y) ShakePhases(Guid instance)
    {
        var b = instance.ToByteArray();
        double Ph(int i) => b[i] / 255.0 * 2 * Math.PI;
        return ([Ph(0), Ph(1), Ph(2)], [Ph(3), Ph(4), Ph(5)]);
    }

    /// <summary>The shake offset (in 1080-line pixels) at clip-local <paramref name="seconds"/>.</summary>
    public static (double X, double Y) ShakeOffset(Clip clip, EffectInstance fx, long t)
    {
        double amount = Value(clip, fx, "amount", t), speed = StaticValue(clip, fx, "speed");
        double sec = (t - clip.Start) / (double)Time.Flicks.PerSecond;
        var (px, py) = ShakePhases(fx.Id);
        double x = 0, y = 0;
        for (int i = 0; i < 3; i++)
        {
            x += ShakeWeights[i] * Math.Sin(2 * Math.PI * ShakeFrequencies[i] * speed * sec + px[i]);
            y += ShakeWeights[i] * Math.Sin(2 * Math.PI * ShakeFrequencies[i] * speed * sec + py[i]);
        }
        return (x * amount, y * amount);
    }

    /// <summary>
    /// Sharpen's colorlevels ranges (8-bit: imin, imax, omin, omax) that scale grainextract's E around 128 by
    /// <paramref name="amount"/>: stretch the input range for amounts above 1, squeeze the output range below 1.
    /// </summary>
    public static (int IMin, int IMax, int OMin, int OMax) SharpenLevels(double amount)
    {
        const double c = 128;
        if (amount >= 1)
        {
            int imin = (int)Math.Round(c - c / amount), imax = (int)Math.Round(c + (255 - c) / amount);
            return (imin, Math.Max(imin + 1, imax), 0, 255);
        }
        return (0, 255, (int)Math.Round(c - c * amount), (int)Math.Round(c + (255 - c) * amount));
    }

    /// <summary>Glow's highlight curve (8-bit, like the exporter's lutrgb): what's above the threshold, stretched to full range.</summary>
    public static int GlowHighlight(int v, double threshold)
    {
        int t = (int)Math.Round(threshold * 255);
        return t >= 255 ? 0 : Math.Clamp((int)Math.Round((v - t) * 255.0 / (255 - t)), 0, 255);
    }

    /// <summary>A setting that doesn't animate (Vignette's size/softness, Shake's speed): its value at the clip's start.</summary>
    public static double StaticValue(Clip clip, EffectInstance fx, string key) => Value(clip, fx, key, clip.Start);

    /// <summary>Vignette mask, 1 in the middle falling to 0 outside: the same function on the GPU and in the export's mask.</summary>
    public static double VignetteMask(double u, double v, double size, double softness)
    {
        double d = Math.Sqrt(u * u + v * v);                                  // u, v in -1..1 across the picture
        double x = Math.Clamp((d - size) / Math.Max(1e-6, softness), 0, 1);
        return 1 - x * x * (3 - 2 * x);                                       // 1 − smoothstep
    }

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
            Blur or Sharpen or Vignette or Shake or Glow => clip.Params.TryGetValue(fx.ParamId("amount"), out var a) && !a.IsAnimated && a.Value <= 0.001,
            Lut => string.IsNullOrEmpty(fx.File) || !System.IO.File.Exists(fx.File)
                   || clip.Params.TryGetValue(fx.ParamId("strength"), out var st) && !st.IsAnimated && st.Value <= 0.001,
            _ => false,
        };
    }

    /// <summary>Effects that change pixels (run in the effect pass chain), as opposed to Shake, which moves the picture.</summary>
    public static IEnumerable<EffectInstance> PixelEffects(Clip clip) => Active(clip).Where(e => e.Type != Shake && !IsAudio(e.Type));

    /// <summary>A clip's (or a track holder's) audio effects that are on, in order.</summary>
    public static IEnumerable<EffectInstance> ActiveAudio(Clip clip) => clip.Effects.Where(e => e.Enabled && IsAudio(e.Type));

    /// <summary>The clip's effects that do something, in order.</summary>
    public static IEnumerable<EffectInstance> Active(Clip clip) =>
        clip.Kind == ClipKind.Media ? clip.Effects.Where(e => Find(e.Type) != null && !IsNeutral(clip, e)) : [];
}
