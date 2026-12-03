namespace BadCut.Core.Model;

public enum TrackKind { Video, Audio }

public sealed class Track
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public TrackKind Kind { get; set; }
    public string Color { get; set; } = "#7C5CFF";
    public bool Muted { get; set; }
    public bool Solo { get; set; }
    public bool Locked { get; set; }
    /// <summary>Video only: hidden tracks are not composited.</summary>
    public bool Hidden { get; set; }
    public double Height { get; set; } = 56;
    /// <summary>Audio: track fader in dB. Video: track opacity 0..100.</summary>
    public double VolumeDb { get; set; }
    public double Pan { get; set; }
    public double Opacity { get; set; } = 100;
    /// <summary>Kept sorted by Start (see <see cref="SortClips"/>).</summary>
    public List<Clip> Clips { get; set; } = [];

    /// <summary>
    /// Video only: holds the track's effects (applied to every clip on it, after the clip's own) and their settings.
    /// A hidden clip starting at 0, so keyframes are in timeline time. Null until the first track effect.
    /// See BadCut.Timeline.TrackEffects.
    /// </summary>
    public Clip? FxHost { get; set; }

    public void SortClips() => Clips.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Id.CompareTo(b.Id));

    public IEnumerable<Clip> ClipsInRange(long from, long to) => Clips.Where(c => c.End > from && c.Start < to);
}
