using BadCut.Core.Time;

namespace BadCut.Core.Model;

public enum MediaKind { Video, Audio, Image }

/// <summary>A reference to an original media file. Never modified — BadCUT is non-destructive.</summary>
public sealed class MediaAsset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    /// <summary>Absolute path at the time of import / last relink.</summary>
    public string Path { get; set; } = "";
    /// <summary>Path relative to the project file, used to find media after a project folder moves.</summary>
    public string? RelativePath { get; set; }
    public MediaKind Kind { get; set; }
    public string Bin { get; set; } = "Footage";
    public List<string> Tags { get; set; } = [];
    public bool Favorite { get; set; }

    /// <summary>Duration in flicks; 0 for still images (they have no intrinsic length).</summary>
    public long Duration { get; set; }
    public long FileSize { get; set; }
    public string Container { get; set; } = "";

    public bool HasVideo { get; set; }
    public string? VideoCodec { get; set; }
    public string? VideoProfile { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public Rational FrameRate { get; set; } = new(30, 1);
    public bool IsVariableFrameRate { get; set; }
    public string? PixelFormat { get; set; }
    public bool HasAlpha { get; set; }
    public string? ColorPrimaries { get; set; }
    public string? ColorTransfer { get; set; }
    public string? ColorSpace { get; set; }
    public string? ColorRange { get; set; }
    /// <summary>Rotation metadata from phones (degrees).</summary>
    public int Rotation { get; set; }

    /// <summary>HasAudio/AudioCodec/AudioChannels/SampleRate describe the FIRST audio stream.</summary>
    public bool HasAudio { get; set; }
    public string? AudioCodec { get; set; }
    public int AudioChannels { get; set; }
    public int SampleRate { get; set; }
    /// <summary>
    /// Every audio stream in the file, in order (e.g. OBS recordings: mix, game, mic). Empty in projects
    /// saved before multi-stream support; use <see cref="AudioStreamCount"/> rather than Count.
    /// </summary>
    public List<AudioStreamInfo> AudioStreams { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public int AudioStreamCount => AudioStreams.Count > 0 ? AudioStreams.Count : HasAudio ? 1 : 0;

    /// <summary>Short label for audio stream <paramref name="index"/>: its title tag, else "Audio N".</summary>
    public string AudioStreamLabel(int index) =>
        index < AudioStreams.Count && !string.IsNullOrWhiteSpace(AudioStreams[index].Title) ? AudioStreams[index].Title! : $"Audio {index + 1}";

    /// <summary>Runtime only (not trusted from disk): set by media validation on load.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsMissing { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsHdr => ColorTransfer is "smpte2084" or "arib-std-b67";

    [System.Text.Json.Serialization.JsonIgnore]
    public string Summary =>
        Kind switch
        {
            MediaKind.Image => $"Image  {Width}×{Height}",
            MediaKind.Audio => $"Audio  {AudioCodec}  {SampleRate / 1000.0:0.#} kHz  {AudioChannels} ch",
            _ => $"Video  {VideoCodec?.ToUpperInvariant()}  {Width}×{Height}  {FrameRate.ToDouble():0.###} FPS{(IsVariableFrameRate ? " (VFR)" : "")}",
        } + (AudioStreamCount > 1 ? $"  ·  {AudioStreamCount} audio tracks" : "");
}

/// <summary>One audio stream inside a media file. Index is the audio-relative index (FFmpeg's a:N).</summary>
public sealed class AudioStreamInfo
{
    public string? Codec { get; set; }
    public int Channels { get; set; }
    public int SampleRate { get; set; }
    /// <summary>The stream's title/handler tag when it says something useful (e.g. "Mic", "Track1").</summary>
    public string? Title { get; set; }
}
