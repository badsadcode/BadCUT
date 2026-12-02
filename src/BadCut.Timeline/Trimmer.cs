using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Core.Time;

namespace BadCut.Timeline;

/// <summary>A part of a media file in source flicks, [In, Out): what the Trimmer marks and drags to the timeline.</summary>
public readonly record struct TrimRange(long In, long Out)
{
    public long Length => Out - In;

    /// <summary>Kept inside the file (0..<paramref name="duration"/>) and at least 1 flick long.</summary>
    public TrimRange Clamp(long duration)
    {
        long a = Math.Clamp(In, 0, Math.Max(0, duration - 1));
        long b = Math.Clamp(Out, a + 1, Math.Max(a + 1, duration));
        return new TrimRange(a, b);
    }
}

/// <summary>
/// The Trimmer (Vegas-style): look at ONE file, mark the part you want, put just that part on the timeline.
/// To play the file it builds a tiny scratch project (the file alone at 0 on its own timeline, frame size and rate of
/// the file), so the very same GPU compositor and audio engine as the main preview draw and play it: what you see in
/// the Trimmer is what lands on the timeline. Timeline time in the scratch project = source time in the file.
/// </summary>
public static class Trimmer
{
    /// <summary>The scratch project for <paramref name="media"/>; <paramref name="fallbackFps"/> for audio-only files.</summary>
    public static Project BuildProject(MediaAsset media, Rational fallbackFps)
    {
        var m = ProjectJson.DeepClone(media);
        m.IsMissing = media.IsMissing;                          // not serialized
        bool video = m.Kind != MediaKind.Audio && m.HasVideo;
        bool sideways = Math.Abs(m.Rotation) % 180 == 90;
        int w = video ? (sideways ? m.Height : m.Width) : 640, h = video ? (sideways ? m.Width : m.Height) : 360;
        var p = new Project
        {
            Name = "Trimmer: " + m.Name,
            Settings = new ProjectSettings
            {
                Width = Math.Max(2, w / 2 * 2), Height = Math.Max(2, h / 2 * 2),
                FrameRate = video && m.FrameRate.Num > 0 ? m.FrameRate : fallbackFps,
            },
            Media = [m],
        };
        var seq = new Sequence { Name = "Trimmer" };
        p.Sequences = [seq];
        p.ActiveSequenceId = seq.Id;
        var v = video ? EditOps.AddTrack(seq, TrackKind.Video) : null;
        var audio = Enumerable.Range(0, m.AudioStreamCount).Select(_ => EditOps.AddTrack(seq, TrackKind.Audio)).ToList();
        EditOps.PlaceMediaAllStreams(p, seq, m, 0, v, audio);
        return p;
    }

    /// <summary>The range that goes to the timeline: the marks, or the whole file where a mark is missing.</summary>
    public static TrimRange Selection(long? markIn, long? markOut, long duration)
    {
        long a = markIn ?? 0, b = markOut ?? duration;
        if (b < a) (a, b) = (b, a);                             // marks set the "wrong" way round
        if (b == a) b = duration;
        return new TrimRange(a, b).Clamp(duration);
    }
}
