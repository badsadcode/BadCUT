namespace BadCut.Core.Model;

public enum ClipKind { Media, Title, SolidColor }

public enum TransitionKind { Dissolve, FadeThroughBlack }

/// <summary>Fade shapes (Vegas's set). Each is one formula used by the preview, the live mixer and the export.</summary>
public enum FadeCurve { Linear, Smooth, EqualPower, Fast, Slow, Sharp }

/// <summary>Title-clip settings (rendered by the exporter's text pass).</summary>
public sealed class TitleSettings
{
    public string Text { get; set; } = "Title";
    public string FontFamily { get; set; } = "Segoe UI";
    /// <summary>The exact font file for FontFamily (+ Bold), found by the UI when the font is picked; the export uses it.</summary>
    public string? FontFile { get; set; }
    public double FontSize { get; set; } = 96;
    public string Color { get; set; } = "#FFFFFF";
    public bool Bold { get; set; } = true;
    public double OutlineWidth { get; set; }
    public string OutlineColor { get; set; } = "#000000";
    public bool Shadow { get; set; } = true;
    /// <summary>Vertical placement: 0 = top, 0.5 = center, 1 = bottom (lower third ≈ 0.8).</summary>
    public double VerticalAnchor { get; set; } = 0.5;
    public string? BackgroundColor { get; set; }

    // ---- layout (sizes are pixels of a 1080-line frame)
    /// <summary>Horizontal placement of the text block: 0 = left edge, 0.5 = centre, 1 = right edge.</summary>
    public double HorizontalAnchor { get; set; } = 0.5;
    public TextAlign Align { get; set; } = TextAlign.Center;
    public bool Italic { get; set; }
    /// <summary>Extra space between letters (px; negative = tighter).</summary>
    public double LetterSpacing { get; set; }
    /// <summary>Line height as a multiple of the font's own.</summary>
    public double LineSpacing { get; set; } = 1.0;

    // ---- look
    /// <summary>Second fill colour: a top-to-bottom gradient from Color to this (null = solid).</summary>
    public string? Color2 { get; set; }
    public string ShadowColor { get; set; } = "#000000";
    public double ShadowOpacity { get; set; } = 0.6;
    public double ShadowDistance { get; set; } = 4.2;
    /// <summary>Direction the shadow falls, degrees (45 = down-right).</summary>
    public double ShadowAngle { get; set; } = 45;
    public double ShadowBlur { get; set; }
    /// <summary>Glow around the letters (null = none).</summary>
    public string? GlowColor { get; set; }
    public double GlowSize { get; set; } = 14;
    public double BoxPadding { get; set; } = 24;
    public double BoxRadius { get; set; }

    public TitleSettings Clone() => (TitleSettings)MemberwiseClone();

    /// <summary>This look (font, colours, effects, placement) with <paramref name="text"/> as the words.</summary>
    public TitleSettings WithText(string text) { var c = Clone(); c.Text = text; return c; }

    /// <summary>Copies every look setting from <paramref name="look"/>, keeping this title's words.</summary>
    public void CopyLookFrom(TitleSettings look)
    {
        foreach (var prop in typeof(TitleSettings).GetProperties())
            if (prop.CanWrite && prop.Name != nameof(Text)) prop.SetValue(this, prop.GetValue(look));
    }
}

/// <summary>
/// A clip on a track. Positions are timeline flicks; <see cref="SourceIn"/> is source flicks.
/// Source time at timeline time t = SourceIn + (t - Start) * Speed (mirrored when reversed).
/// </summary>
public sealed class Clip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public ClipKind Kind { get; set; } = ClipKind.Media;
    public Guid MediaId { get; set; }
    /// <summary>Which of the media's audio streams an audio clip plays (FFmpeg a:N). 0 for old projects.</summary>
    public int AudioStream { get; set; }
    public string Name { get; set; } = "";
    public long Start { get; set; }
    public long Duration { get; set; }
    public long SourceIn { get; set; }
    public double Speed { get; set; } = 1.0;
    public bool Reverse { get; set; }
    public bool PreservePitch { get; set; } = true;
    /// <summary>Vegas-style looping: trimming past the end of the media wraps back to its start.</summary>
    public bool Loop { get; set; } = true;
    public long FadeIn { get; set; }
    public long FadeOut { get; set; }
    public FadeCurve FadeCurve { get; set; } = FadeCurve.Smooth;
    /// <summary>Shape of the fade-in / fade-out when set; otherwise <see cref="FadeCurve"/> (or the crossfade default).</summary>
    public FadeCurve? FadeInCurve { get; set; }
    public FadeCurve? FadeOutCurve { get; set; }
    /// <summary>Transition used when this clip overlaps the previous clip on its track.</summary>
    public TransitionKind TransitionIn { get; set; } = TransitionKind.Dissolve;
    /// <summary>Clips sharing a link group move/trim/split together (e.g. video + its audio).</summary>
    /// <summary>Effects (BadFX) in the order they run; their settings are in <see cref="Params"/>.</summary>
    public List<EffectInstance> Effects { get; set; } = [];
    /// <summary>Masks on the picture (see <see cref="Model.Masks"/>); their place, size, feather… are in <see cref="Params"/>.</summary>
    public List<MaskShape> Masks { get; set; } = [];
    /// <summary>What the masks do: cut the picture, or limit the clip's effects to the masked area.</summary>
    public MaskTarget MaskTarget { get; set; } = MaskTarget.Picture;
    public Guid? LinkGroup { get; set; }
    /// <summary>Fit/Fill override for this clip; null follows <see cref="ProjectSettings.DefaultFit"/>.</summary>
    public FrameFit? Fit { get; set; }
    public string? Color { get; set; }
    public string? SolidColor { get; set; }
    public TitleSettings? Title { get; set; }
    public Dictionary<string, AnimatedValue> Params { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public long End => Start + Duration;

    /// <summary>How much source material the clip consumes, in source flicks.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public long SourceLength => (long)Math.Round(Duration * Speed, MidpointRounding.AwayFromZero);

    public bool Contains(long t) => t >= Start && t < End;

    public FrameFit EffectiveFit(ProjectSettings settings) => Fit ?? settings.DefaultFit;

    /// <summary>Source time displayed at timeline time <paramref name="t"/>.</summary>
    /// <param name="loopLength">The media's duration. When &gt; 0 and the clip loops, source time wraps around it.</param>
    public long SourceTimeAt(long t, long loopLength = 0)
    {
        long local = (long)Math.Round((t - Start) * Speed, MidpointRounding.AwayFromZero);
        if (Reverse) return SourceIn + SourceLength - local;
        long s = SourceIn + local;
        return loopLength > 0 && s >= loopLength ? s % loopLength : s;
    }

    /// <summary>True when this clip plays past the end of its media and wraps around.</summary>
    public bool IsLooping(long mediaDuration) => Loop && !Reverse && mediaDuration > 0 && SourceIn + SourceLength > mediaDuration;

    /// <summary>Timeline times where the media wraps back to its start (drawn as notches, like Vegas).</summary>
    public IEnumerable<long> LoopPoints(long mediaDuration)
    {
        if (!Loop || Reverse || mediaDuration <= 0) yield break;
        for (long k = SourceIn / mediaDuration + 1; ; k++)
        {
            long t = Start + (long)Math.Round((k * mediaDuration - SourceIn) / Speed);
            if (t >= End) yield break;
            if (t > Start) yield return t;
        }
    }

    public double Param(string id, long timelineTime) =>
        Params.TryGetValue(id, out var v) ? v.Evaluate(timelineTime - Start) : ParamIds.DefaultOf(id);

    public AnimatedValue GetOrCreateParam(string id)
    {
        if (!Params.TryGetValue(id, out var v))
        {
            v = new AnimatedValue(ParamIds.DefaultOf(id));
            Params[id] = v;
        }
        return v;
    }

    /// <summary>Deep copy with a NEW id (link group is preserved — caller decides).</summary>
    public Clip CloneWithNewId()
    {
        var c = (Clip)MemberwiseClone();
        c.Id = Guid.NewGuid();
        c.Title = Title?.Clone();
        c.Params = Params.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());
        c.Effects = Effects.Select(e => e.Clone()).ToList();                 // same instance ids: their params were copied too
        c.Masks = Masks.Select(m => new MaskShape { Id = m.Id, Name = m.Name, Kind = m.Kind, Invert = m.Invert, Combine = m.Combine, Enabled = m.Enabled,
            Points = m.Points.Select(pt => new MaskPoint(pt.X, pt.Y)).ToList() }).ToList();   // same ids: their params were copied too
        return c;
    }
}
