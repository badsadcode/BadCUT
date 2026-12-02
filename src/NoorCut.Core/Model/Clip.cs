namespace NoorCut.Core.Model;

public enum ClipKind { Media, Title, SolidColor }

public enum TransitionKind { Dissolve, FadeThroughBlack }

public enum FadeCurve { Linear, Smooth, EqualPower }

/// <summary>Title-clip settings (rendered by the exporter's text pass).</summary>
public sealed class TitleSettings
{
    public string Text { get; set; } = "Title";
    public string FontFamily { get; set; } = "Segoe UI";
    public double FontSize { get; set; } = 96;
    public string Color { get; set; } = "#FFFFFF";
    public bool Bold { get; set; } = true;
    public double OutlineWidth { get; set; }
    public string OutlineColor { get; set; } = "#000000";
    public bool Shadow { get; set; } = true;
    /// <summary>Vertical placement: 0 = top, 0.5 = center, 1 = bottom (lower third ≈ 0.8).</summary>
    public double VerticalAnchor { get; set; } = 0.5;
    public string? BackgroundColor { get; set; }

    public TitleSettings Clone() => (TitleSettings)MemberwiseClone();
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
    public string Name { get; set; } = "";
    public long Start { get; set; }
    public long Duration { get; set; }
    public long SourceIn { get; set; }
    public double Speed { get; set; } = 1.0;
    public bool Reverse { get; set; }
    public bool PreservePitch { get; set; } = true;
    public long FadeIn { get; set; }
    public long FadeOut { get; set; }
    public FadeCurve FadeCurve { get; set; } = FadeCurve.Smooth;
    /// <summary>Transition used when this clip overlaps the previous clip on its track.</summary>
    public TransitionKind TransitionIn { get; set; } = TransitionKind.Dissolve;
    /// <summary>Clips sharing a link group move/trim/split together (e.g. video + its audio).</summary>
    public Guid? LinkGroup { get; set; }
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

    /// <summary>Source time displayed at timeline time <paramref name="t"/>.</summary>
    public long SourceTimeAt(long t)
    {
        long local = (long)Math.Round((t - Start) * Speed, MidpointRounding.AwayFromZero);
        return Reverse ? SourceIn + SourceLength - local : SourceIn + local;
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
        return c;
    }
}
