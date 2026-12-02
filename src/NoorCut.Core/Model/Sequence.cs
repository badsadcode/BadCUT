namespace NoorCut.Core.Model;

public sealed class Marker
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long Position { get; set; }
    public string Name { get; set; } = "";
    public string Color { get; set; } = "#B388FF";
}

public sealed class Region
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public long Start { get; set; }
    public long End { get; set; }
    public string Name { get; set; } = "";
}

/// <summary>A timeline. Tracks are in display order: index 0 is the TOP row (and the top video layer).</summary>
public sealed class Sequence
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Main";
    public List<Track> Tracks { get; set; } = [];
    public List<Marker> Markers { get; set; } = [];
    public List<Region> Regions { get; set; } = [];
    public long? LoopStart { get; set; }
    public long? LoopEnd { get; set; }
    public double MasterVolumeDb { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<Track> VideoTracks => Tracks.Where(t => t.Kind == TrackKind.Video);
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<Track> AudioTracks => Tracks.Where(t => t.Kind == TrackKind.Audio);
    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<Clip> AllClips => Tracks.SelectMany(t => t.Clips);

    [System.Text.Json.Serialization.JsonIgnore]
    public long Duration => Tracks.SelectMany(t => t.Clips).Select(c => c.End).DefaultIfEmpty(0).Max();

    public Track? FindTrackOf(Clip clip) => Tracks.FirstOrDefault(t => t.Clips.Contains(clip));
    public Track? FindTrack(Guid id) => Tracks.FirstOrDefault(t => t.Id == id);
    public Clip? FindClip(Guid id) => AllClips.FirstOrDefault(c => c.Id == id);
}
