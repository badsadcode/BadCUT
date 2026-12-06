using BadCut.Core.Model;

namespace BadCut.Timeline;

public enum PresetKind
{
    /// <summary>Makes a new clip (title, solid colour): inserted at the playhead or where it is dropped.</summary>
    Generator,
    /// <summary>Changes an existing clip (an effect with settings, a colour look).</summary>
    ClipChange,
}

/// <summary>One tile in the gallery: a named variant of a generator, effect or look.</summary>
/// <param name="Id">Stable id ("effect/glow/bloom"): used for favourites and drag and drop.</param>
/// <param name="Section">Top filter: "Generators", "Effects" or "Looks".</param>
/// <param name="Group">The left-hand list entry ("Titles & Text", "Glow"…).</param>
public sealed record Preset(string Id, string Section, string Group, string Name, PresetKind Kind, string Description)
{
    /// <summary>Generators: the new clip (no start, no track yet).</summary>
    public Func<Clip>? Create { get; init; }
    /// <summary>Clip changes: applied to a clip (inside an undo step).</summary>
    public Action<Clip>? Apply { get; init; }
    /// <summary>Generators: the title look, for drawing the tile.</summary>
    public TitleSettings? Title { get; init; }
    /// <summary>Generators: the solid colour, for drawing the tile.</summary>
    public string? Color { get; init; }
    /// <summary>The effect this tile adds (null for looks and generators).</summary>
    public string? EffectType { get; init; }
    /// <summary>An audio preset: goes on audio clips and audio tracks.</summary>
    public bool IsAudio => Section == Presets.AudioSection;
}

/// <summary>
/// The gallery's built-in presets (Vegas's "Video FX" / "Media Generators" thumbnails). Everything here is an ordinary
/// clip or ordinary effect settings, so a preset is only a starting point: tweak it in the Inspector afterwards.
/// </summary>
public static class Presets
{
    public const string Generators = "Generators", EffectsSection = "Effects", Looks = "Looks", AudioSection = "Audio";

    /// <summary>The built-in title looks (also the Inspector's preset buttons). Each changes a look, keeping the words.</summary>
    public static readonly IReadOnlyList<(string Name, string Sample, Action<TitleSettings> Apply)> TitleLooks =
    [
        ("Plain", "Sample Text", s => { }),
        ("Centered", "Big Title", s => { s.VerticalAnchor = 0.5; s.HorizontalAnchor = 0.5; s.FontSize = 110; s.BackgroundColor = null; s.Align = TextAlign.Center; }),
        ("Lower third", "Jane Doe", s => { s.VerticalAnchor = 0.85; s.HorizontalAnchor = 0.08; s.Align = TextAlign.Left; s.FontSize = 54; s.BackgroundColor = "#000000AA"; s.BoxRadius = 10; s.Bold = true; }),
        ("Credits", "Directed by\nSomebody", s => { s.VerticalAnchor = 0.5; s.FontSize = 44; s.Bold = false; s.BackgroundColor = null; s.LineSpacing = 1.3; }),
        ("Neon", "NEON", s => { s.Color = "#FFFFFF"; s.GlowColor = "#FF5AA0"; s.GlowSize = 18; s.Shadow = false; s.BackgroundColor = null; }),
        ("Gold", "GOLDEN", s => { s.Color = "#FFE9A8"; s.Color2 = "#C8902A"; s.OutlineWidth = 2; s.OutlineColor = "#3A2408"; s.Shadow = true; s.ShadowBlur = 10; s.ShadowDistance = 6; }),
        ("Outline", "BOLD MOVE", s => { s.Color = "#FFFFFF"; s.OutlineWidth = 5; s.OutlineColor = "#000000"; s.Shadow = false; s.FontSize = 110; }),
        ("Soft shadow", "Gentle", s => { s.Shadow = true; s.ShadowBlur = 16; s.ShadowDistance = 8; s.ShadowOpacity = 0.75; s.Bold = false; }),
        ("Boxed", "BREAKING", s => { s.BackgroundColor = "#D7263DFF"; s.BoxPadding = 28; s.BoxRadius = 6; s.Shadow = false; s.FontSize = 80; }),
        ("Sunset", "Sunset", s => { s.Color = "#FFD27A"; s.Color2 = "#FF5A6E"; s.Shadow = true; s.ShadowBlur = 12; s.FontSize = 120; s.Italic = true; }),
        ("Ice", "FROZEN", s => { s.Color = "#FFFFFF"; s.Color2 = "#8FD3FF"; s.GlowColor = "#4FB4FF"; s.GlowSize = 12; s.Shadow = false; s.LetterSpacing = 12; }),
        ("Subtitle", "Words people say", s => { s.VerticalAnchor = 0.9; s.FontSize = 48; s.Bold = false; s.BackgroundColor = "#00000099"; s.BoxPadding = 12; s.BoxRadius = 4; s.Shadow = false; }),
    ];

    public static readonly IReadOnlyList<(string Name, string Hex)> SolidColours =
    [
        ("Black", "#000000"), ("White", "#FFFFFF"), ("Charcoal", "#24242C"), ("Midnight", "#121A33"), ("Purple", "#6B3FD4"),
        ("Teal", "#159A9C"), ("Orange", "#F08A24"), ("Red", "#D7263D"), ("Green screen", "#00B140"), ("Blue screen", "#0047BB"),
    ];

    private static Preset Fx(string type, string group, string name, string desc, params (string Key, double Value)[] values) =>
        new($"effect/{type}/{Slug(name)}", EffectsSection, group, name, PresetKind.ClipChange, desc)
        {
            EffectType = type,
            Apply = c =>
            {
                var fx = Effects.Add(c, type);
                foreach (var (key, v) in values) c.GetOrCreateParam(fx.ParamId(key)).Value = v;
            },
        };

    private static Preset Look(string name, string desc, double exposure = 0, double contrast = 1, double saturation = 1, double temperature = 0, double tint = 0,
        params (string Id, double Value)[] wheels) =>
        new($"look/{Slug(name)}", Looks, "Colour looks", name, PresetKind.ClipChange, desc)
        {
            Apply = c =>
            {
                // A look replaces the clip's grading (any grading keyframes too).
                foreach (var (id, v) in new[] { (ParamIds.Exposure, exposure), (ParamIds.Contrast, contrast), (ParamIds.Saturation, saturation), (ParamIds.Temperature, temperature), (ParamIds.Tint, tint) })
                {
                    if (Math.Abs(v - ParamIds.DefaultOf(id)) < 1e-9) c.Params.Remove(id);
                    else c.Params[id] = new AnimatedValue(v);
                }
                foreach (var id in ColorWheels.AllParamIds) c.Params.Remove(id);
                foreach (var (id, v) in wheels) c.Params[id] = new AnimatedValue(v);
            },
        };

    /// <summary>An audio preset: one or more audio effects with settings.</summary>
    private static Preset Sound(string group, string name, string desc, params (string Type, (string Key, double Value)[] Values)[] effects) =>
        new($"audio/{Slug(group)}/{Slug(name)}", AudioSection, group, name, PresetKind.ClipChange, desc)
        {
            EffectType = effects[0].Type,
            Apply = c =>
            {
                foreach (var (type, values) in effects)
                {
                    var fx = Effects.Add(c, type);
                    foreach (var (key, v) in values) c.GetOrCreateParam(fx.ParamId(key)).Value = v;
                }
            },
        };

    /// <summary>A mask preset: adds masks (and maybe an effect) to a video clip.</summary>
    private static Preset MaskPreset(string name, string desc, Action<Clip> apply) =>
        new($"mask/{Slug(name)}", EffectsSection, "Masks", name, PresetKind.ClipChange, desc) { Apply = apply };

    private static MaskShape AddMask(Clip c, MaskShapeKind kind, double x, double y, double w, double h, double feather)
    {
        var m = Masks.Add(c, kind);
        foreach (var (k, v) in new[] { ("x", x), ("y", y), ("w", w), ("h", h), ("feather", feather) }) c.GetOrCreateParam(m.ParamId(k)).Value = v;
        return m;
    }

    public static string Slug(string s) => new string(s.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');

    public static readonly IReadOnlyList<Preset> All = Build();

    private static List<Preset> Build()
    {
        var list = new List<Preset>();
        foreach (var (name, sample, apply) in TitleLooks)
        {
            var look = new TitleSettings { Text = sample };
            apply(look);
            list.Add(new Preset($"title/{Slug(name)}", Generators, "Titles & Text", name, PresetKind.Generator, "A title clip with this look. Change the words and the style in the Inspector.")
            {
                Title = look,
                Create = () => new Clip { Kind = ClipKind.Title, Name = sample.Split('\n')[0], Duration = Core.Time.Flicks.PerSecond * 4,
                    FadeIn = Core.Time.Flicks.PerSecond / 2, FadeOut = Core.Time.Flicks.PerSecond / 2, Title = look.Clone() },
            });
        }
        foreach (var (name, hex) in SolidColours)
            list.Add(new Preset($"solid/{Slug(name)}", Generators, "Solid colour", name, PresetKind.Generator, "A full-frame colour: backgrounds, fades through a colour, a backing for titles.")
            {
                Color = hex,
                Create = () => new Clip { Kind = ClipKind.SolidColor, Name = name, SolidColor = hex, Duration = Core.Time.Flicks.PerSecond * 3 },
            });

        list.Add(Fx(Effects.Blur, "Blur", "Soft", "A gentle blur.", ("amount", 3)));
        list.Add(Fx(Effects.Blur, "Blur", "Medium", "Out of focus.", ("amount", 8)));
        list.Add(Fx(Effects.Blur, "Blur", "Heavy", "Background-blur strength: put titles over it.", ("amount", 24)));
        list.Add(Fx(Effects.Sharpen, "Sharpen", "Light", "A touch crisper.", ("amount", 0.5), ("radius", 1.2)));
        list.Add(Fx(Effects.Sharpen, "Sharpen", "Crisp", "Clearly sharper detail.", ("amount", 1.0), ("radius", 1.5)));
        list.Add(Fx(Effects.Sharpen, "Sharpen", "Strong", "Very sharp (shows noise too).", ("amount", 2.0), ("radius", 2.0)));
        list.Add(Fx(Effects.Vignette, "Vignette", "Soft", "Slightly darker corners.", ("amount", 0.35), ("size", 0.85), ("softness", 0.9)));
        list.Add(Fx(Effects.Vignette, "Vignette", "Classic", "Draws the eye to the middle.", ("amount", 0.55), ("size", 0.75), ("softness", 0.6)));
        list.Add(Fx(Effects.Vignette, "Vignette", "Dark", "A heavy, moody frame.", ("amount", 0.9), ("size", 0.55), ("softness", 0.5)));
        list.Add(Fx(Effects.Glow, "Glow", "Subtle", "Bright parts bloom a little.", ("amount", 0.35), ("radius", 12), ("threshold", 0.75)));
        list.Add(Fx(Effects.Glow, "Glow", "Bloom", "Highlights spill light.", ("amount", 0.7), ("radius", 22), ("threshold", 0.6)));
        list.Add(Fx(Effects.Glow, "Glow", "Dreamy", "Soft, glowing, a bit hazy.", ("amount", 1.0), ("radius", 40), ("threshold", 0.4)));
        list.Add(Fx(Effects.Shake, "Camera shake", "Handheld", "A light handheld wobble.", ("amount", 4), ("speed", 1.2)));
        list.Add(Fx(Effects.Shake, "Camera shake", "Action", "Energetic shake.", ("amount", 14), ("speed", 3)));
        list.Add(Fx(Effects.Shake, "Camera shake", "Earthquake", "Big, fast shaking: hits, explosions.", ("amount", 40), ("speed", 8)));

        list.Add(Sound("Voice", "Clear voice", "Cuts rumble and brings speech forward.",
            (Effects.Eq, [("lowcut", 80), ("mid", 3), ("midfreq", 3000), ("treble", 2)])));
        list.Add(Sound("Voice", "Warm voice", "Fuller, softer: a radio-ish warmth.",
            (Effects.Eq, [("lowcut", 60), ("bass", 3), ("mid", -1.5), ("midfreq", 800), ("treble", -2)])));
        list.Add(Sound("Voice", "Podcast voice", "Clear and steady: EQ plus compression, ready to talk.",
            (Effects.Eq, [("lowcut", 80), ("mid", 3), ("midfreq", 3000)]),
            (Effects.Compressor, [("threshold", -22), ("ratio", 3.5), ("attack", 8), ("release", 150), ("makeup", 5)])));
        list.Add(Sound("Voice", "Phone call", "Thin and boxy, like through a phone speaker.",
            (Effects.Eq, [("lowcut", 300), ("bass", -15), ("mid", 6), ("midfreq", 1500), ("treble", -15)])));
        list.Add(Sound("Dynamics", "Gentle compression", "Smooths out loud and quiet bits without being heard.",
            (Effects.Compressor, [("threshold", -18), ("ratio", 2), ("attack", 20), ("release", 250), ("makeup", 2)])));
        list.Add(Sound("Dynamics", "Punchy", "Tighter, louder music and effects.",
            (Effects.Compressor, [("threshold", -16), ("ratio", 4), ("attack", 30), ("release", 200), ("makeup", 4)])));
        list.Add(Sound("Dynamics", "Leveller", "Strong compression for very uneven recordings.",
            (Effects.Compressor, [("threshold", -30), ("ratio", 8), ("attack", 5), ("release", 300), ("makeup", 10)])));
        list.Add(Sound("Clean-up", "Silence the hum", "A noise gate: quiet background disappears between words.",
            (Effects.Gate, [("threshold", -45), ("reduction", -30), ("attack", 10), ("release", 200)])));
        list.Add(Sound("Clean-up", "Cut the rumble", "Removes wind, handling noise and low hum below 100 Hz.",
            (Effects.Eq, [("lowcut", 100)])));

        list.Add(MaskPreset("Blur a face", "Blurs only inside an oval: move it onto the face (Inspector › Masks › Edit on preview).", c =>
        {
            var fx = Effects.Add(c, Effects.Blur);
            c.GetOrCreateParam(fx.ParamId("amount")).Value = 18;
            AddMask(c, MaskShapeKind.Ellipse, 0.5, 0.42, 0.22, 0.42, 30);
            c.MaskTarget = MaskTarget.Effects;
        }));
        list.Add(MaskPreset("Spotlight", "Only a soft circle of the picture shows.", c => { AddMask(c, MaskShapeKind.Ellipse, 0.5, 0.5, 0.62, 0.95, 160); c.MaskTarget = MaskTarget.Picture; }));
        list.Add(MaskPreset("Round picture", "A circle with a soft edge: for picture-in-picture.", c => { AddMask(c, MaskShapeKind.Ellipse, 0.5, 0.5, 0.5625, 1, 4); c.MaskTarget = MaskTarget.Picture; }));
        list.Add(MaskPreset("Cinema bars", "Wide-screen bars top and bottom.", c => { AddMask(c, MaskShapeKind.Rectangle, 0.5, 0.5, 1.02, 0.76, 0); c.MaskTarget = MaskTarget.Picture; }));
        list.Add(MaskPreset("Left half", "Only the left half shows: for a split screen with another clip.", c => { AddMask(c, MaskShapeKind.Rectangle, 0.25, 0.5, 0.5, 1.02, 0); c.MaskTarget = MaskTarget.Picture; }));

        list.Add(Look("Warm", "Golden, cosy light.", temperature: 30, saturation: 1.1));
        list.Add(Look("Cool", "Blue, crisp, wintry.", temperature: -30));
        list.Add(Look("Punchy", "More contrast and colour.", contrast: 1.2, saturation: 1.3));
        list.Add(Look("Faded", "Soft, low-contrast, film-like.", contrast: 0.8, saturation: 0.8, exposure: 0.1));
        list.Add(Look("Black & white", "No colour.", saturation: 0, contrast: 1.1));
        list.Add(Look("Moody", "Darker and heavier.", exposure: -0.35, contrast: 1.15, saturation: 0.85, temperature: -10));
        list.Add(Look("Bright", "Lifted, airy.", exposure: 0.35, contrast: 0.95));
        list.Add(Look("Magenta pop", "A pink-tinted stylised look.", tint: 25, saturation: 1.15));
        // Wheel looks: different colours in the shadows and the highlights.
        list.Add(Look("Teal & orange", "Blockbuster: teal shadows, warm skin and highlights.", contrast: 1.08, wheels:
            [(ColorWheels.X(ColorWheels.Wheel.Lift), -0.55), (ColorWheels.Y(ColorWheels.Wheel.Lift), -0.25),
             (ColorWheels.X(ColorWheels.Wheel.Gain), 0.35), (ColorWheels.Y(ColorWheels.Wheel.Gain), 0.2)]));
        list.Add(Look("Moonlight", "Night-time blue, deep shadows.", exposure: -0.2, saturation: 0.8, wheels:
            [(ColorWheels.X(ColorWheels.Wheel.Lift), -0.35), (ColorWheels.Y(ColorWheels.Wheel.Lift), -0.55),
             (ColorWheels.Master(ColorWheels.Wheel.Lift), -0.25), (ColorWheels.X(ColorWheels.Wheel.Gain), -0.2), (ColorWheels.Y(ColorWheels.Wheel.Gain), -0.3)]));
        return list;
    }

    public static Preset? Find(string id) => All.FirstOrDefault(p => p.Id == id);
}
