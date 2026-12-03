using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Timeline;

namespace BadCut.Export;

/// <summary>What an audio-only export writes.</summary>
public enum AudioFiles { Mix, Stems, MixAndStems }

/// <summary>
/// Stems: one file per audio track. Each stem is the normal export of a copy of the project in which only that track
/// is heard, so it carries the track's clips, fades, gains, pan and the master volume, and the stems add up to the mix.
/// Loudness normalization and the peak limiter stay on the mixed file only: applied per stem they'd change each one
/// differently and the stems would no longer sum to the mix.
/// </summary>
public static class Stems
{
    /// <summary>Tracks that get a stem: heard in the mix (mute/solo respected) with a clip in [start, end).</summary>
    public static List<Track> TracksFor(Sequence seq, long start, long end) =>
        seq.AudioTracks.Where(t => TimelineEvaluator.IsTrackAudible(seq, t) && t.Clips.Any(c => c.End > start && c.Start < end)).ToList();

    /// <summary>A copy of the project where only <paramref name="trackId"/> is heard.</summary>
    public static Project Solo(Project p, Guid sequenceId, Guid trackId)
    {
        var copy = ProjectJson.DeepClone(p);
        foreach (var m in copy.Media) m.IsMissing = p.FindMedia(m.Id)?.IsMissing ?? false;
        var seq = copy.Sequences.First(s => s.Id == sequenceId);
        foreach (var t in seq.AudioTracks) { t.Solo = false; t.Muted = t.Id != trackId; }
        return copy;
    }

    /// <summary>"A1 Dialogue": the track's position and name, for file names that sort in timeline order.</summary>
    public static string Label(Sequence seq, Track t) => $"A{seq.AudioTracks.ToList().IndexOf(t) + 1} {t.Name}";

    /// <summary>A track or stream name made safe for a file name.</summary>
    public static string SafeName(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(s.Select(ch => bad.Contains(ch) ? '_' : ch).ToArray()).Trim().TrimEnd('.');
        return clean.Length == 0 ? "audio" : clean;
    }

    /// <summary>The jobs for one audio-only export of <paramref name="mix"/>: the mix, its stems, or both.</summary>
    public static List<ExportJob> Expand(Project p, ExportJob mix, AudioFiles mode)
    {
        var jobs = new List<ExportJob>();
        if (mode != AudioFiles.Stems) jobs.Add(mix);
        if (mode == AudioFiles.Mix) return jobs;
        var seq = p.Sequences.First(s => s.Id == mix.SequenceId);
        var stemProfile = mix.Profile.Clone();
        stemProfile.NormalizeLufs = null;
        stemProfile.LimitPeaks = false;
        string dir = Path.GetDirectoryName(mix.OutputPath)!, name = Path.GetFileNameWithoutExtension(mix.OutputPath);
        foreach (var t in TracksFor(seq, mix.RangeStart, mix.RangeEnd))
        {
            string file = Path.Combine(dir, $"{name} - {SafeName(Label(seq, t))}{stemProfile.Extension}");
            jobs.Add(new ExportJob(Solo(p, seq.Id, t.Id), seq.Id, stemProfile, file, mix.RangeStart, mix.RangeEnd) { AllowOverwrite = mix.AllowOverwrite });
        }
        return jobs;
    }
}
