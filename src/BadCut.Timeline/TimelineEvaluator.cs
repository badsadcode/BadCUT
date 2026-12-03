using BadCut.Core.Model;

namespace BadCut.Timeline;

/// <summary>One composited layer at a given time. Layers are returned bottom-to-top.</summary>
public sealed record VideoLayer(Track Track, Clip Clip, MediaAsset? Media, long SourceTime, double Opacity,
    double X, double Y, double Scale, double Rotation,
    double Exposure, double Contrast, double Saturation, double Temperature, double Tint);

public sealed record AudioSource(Track Track, Clip Clip, MediaAsset? Media, long SourceTime, double Gain, double Pan);

/// <summary>
/// Deterministic "what is on screen / in the speakers at time t". Pure function of the model, so the
/// preview and the exporter cannot disagree about edit semantics.
/// </summary>
public static class TimelineEvaluator
{
    public static bool IsTrackAudible(Sequence seq, Track t)
    {
        bool anySolo = seq.Tracks.Any(x => x.Kind == t.Kind && x.Solo);
        if (t.Muted) return false;
        if (t.Kind == TrackKind.Video && t.Hidden) return false;
        return !anySolo || t.Solo;
    }

    public static List<VideoLayer> EvaluateVideo(Project p, Sequence seq, long t)
    {
        var layers = new List<VideoLayer>();
        // Bottom track first. Tracks[0] is the top row, so iterate backwards.
        for (int i = seq.Tracks.Count - 1; i >= 0; i--)
        {
            var track = seq.Tracks[i];
            if (track.Kind != TrackKind.Video || !IsTrackAudible(seq, track)) continue;
            // Earlier clips first so the incoming clip of a crossfade is drawn on top.
            foreach (var c0 in track.Clips.Where(c => c.Contains(t)).OrderBy(c => c.Start))
            {
                var c = TrackEffects.Apply(track, c0);              // the clip's own effects, then the track's
                var env = ClipTiming.GetEnvelope(track, c0);
                double opacity = c.Param(ParamIds.Opacity, t) / 100.0 * ClipTiming.VideoFadeFactor(c, env, t) * track.Opacity / 100.0;
                if (opacity <= 0) continue;
                layers.Add(new VideoLayer(track, c, p.FindMedia(c.MediaId), c.SourceTimeAt(t, p.FindMedia(c.MediaId)?.Duration ?? 0), Math.Clamp(opacity, 0, 1),
                    c.Param(ParamIds.PositionX, t), c.Param(ParamIds.PositionY, t), c.Param(ParamIds.Scale, t) / 100.0,
                    c.Param(ParamIds.Rotation, t), c.Param(ParamIds.Exposure, t), c.Param(ParamIds.Contrast, t),
                    c.Param(ParamIds.Saturation, t), c.Param(ParamIds.Temperature, t), c.Param(ParamIds.Tint, t)));
            }
        }
        return layers;
    }

    public static List<AudioSource> EvaluateAudio(Project p, Sequence seq, long t)
    {
        var result = new List<AudioSource>();
        foreach (var track in seq.AudioTracks)
        {
            if (!IsTrackAudible(seq, track)) continue;
            double trackGain = DbToGain(track.VolumeDb) * DbToGain(seq.MasterVolumeDb);
            foreach (var c in track.Clips.Where(c => c.Contains(t)))
            {
                var env = ClipTiming.GetEnvelope(track, c);
                double g = DbToGain(c.Param(ParamIds.Volume, t)) * ClipTiming.AudioFadeFactor(c, env, t) * trackGain;
                result.Add(new AudioSource(track, c, p.FindMedia(c.MediaId), c.SourceTimeAt(t, p.FindMedia(c.MediaId)?.Duration ?? 0), g,
                    Math.Clamp(track.Pan + c.Param(ParamIds.Pan, t), -1, 1)));
            }
        }
        return result;
    }

    public static double DbToGain(double db) => db <= -96 ? 0 : Math.Pow(10, db / 20.0);
}
