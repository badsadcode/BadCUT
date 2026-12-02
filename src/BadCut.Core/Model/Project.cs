using BadCut.Core.Time;

namespace BadCut.Core.Model;

public sealed class ProjectSettings
{
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public Rational FrameRate { get; set; } = FrameRates.Fps60;
    public int SampleRate { get; set; } = 48000;
    public int AudioChannels { get; set; } = 2;
    public string BackgroundColor { get; set; } = "#000000";
    /// <summary>How clips whose shape differs from the frame are framed, unless a clip overrides it.</summary>
    public FrameFit DefaultFit { get; set; } = FrameFit.Fit;
}

/// <summary>
/// Framing for media whose aspect ratio differs from the project's. Fit shows the whole picture with bars;
/// Fill covers the frame and crops the overflow (Position X/Y then pans the crop, keyframes included).
/// Blur shows the whole picture like Fit, over a blurred, frame-filling copy of itself instead of bars.
/// </summary>
public enum FrameFit { Fit, Fill, Blur }

public sealed class Project
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Untitled";
    public ProjectSettings Settings { get; set; } = new();
    public List<MediaAsset> Media { get; set; } = [];
    public List<Sequence> Sequences { get; set; } = [];
    public Guid ActiveSequenceId { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Sequence ActiveSequence =>
        Sequences.FirstOrDefault(s => s.Id == ActiveSequenceId) ?? Sequences.First();

    public MediaAsset? FindMedia(Guid id) => Media.FirstOrDefault(m => m.Id == id);

    [System.Text.Json.Serialization.JsonIgnore]
    public long FrameDuration => FrameRates.FrameDuration(Settings.FrameRate);

    /// <summary>A new project with the default Vegas-ish track layout from the mockup.</summary>
    public static Project CreateDefault(string name = "Untitled")
    {
        var seq = new Sequence { Name = "Main" };
        seq.Tracks.Add(new Track { Name = "Titles", Kind = TrackKind.Video, Color = "#8B6CFF", Height = 40 });
        seq.Tracks.Add(new Track { Name = "Overlay", Kind = TrackKind.Video, Color = "#6C7BFF", Height = 40 });
        seq.Tracks.Add(new Track { Name = "Footage", Kind = TrackKind.Video, Color = "#5B8CFF", Height = 56 });
        seq.Tracks.Add(new Track { Name = "Dialogue", Kind = TrackKind.Audio, Color = "#3FBF7F", Height = 44 });
        seq.Tracks.Add(new Track { Name = "Music", Kind = TrackKind.Audio, Color = "#3FBF7F", Height = 44 });
        seq.Tracks.Add(new Track { Name = "SFX", Kind = TrackKind.Audio, Color = "#4C7FD9", Height = 40 });
        return new Project { Name = name, Sequences = [seq], ActiveSequenceId = seq.Id };
    }
}
