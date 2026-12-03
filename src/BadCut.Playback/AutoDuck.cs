using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Core.Time;

namespace BadCut.Playback;

/// <summary>How auto-ducking listens and how deep/fast it dips.</summary>
public sealed record DuckSettings
{
    /// <summary>How far the music goes down while someone talks (dB, negative).</summary>
    public double DuckDb { get; init; } = -12;
    /// <summary>Voice louder than this (RMS, dBFS over 20 ms) counts as talking. Lower = more sensitive.</summary>
    public double ThresholdDb { get; init; } = -40;
    /// <summary>The dip starts this long before the voice, so the first word is clear.</summary>
    public double FadeDownSeconds { get; init; } = 0.3;
    /// <summary>How long the music takes to come back after the voice stops.</summary>
    public double FadeUpSeconds { get; init; } = 0.8;
    /// <summary>Pauses shorter than this stay ducked (no pumping between sentences).</summary>
    public double HoldSeconds { get; init; } = 0.8;
    /// <summary>Sounds shorter than this are ignored (clicks, breaths).</summary>
    public double MinSpeechSeconds { get; init; } = 0.2;
}

/// <summary>
/// Auto-ducking: the music dips under the voice. BadCUT listens to the voice tracks (mixed by the live mixer, so with
/// their own gains, fades and mutes), finds where someone talks, and writes the dip as ordinary volume keyframes on the
/// music clips. Keyframes, not a live effect: you see the envelope on the clip, can drag it, undo it, and the export
/// plays exactly what the preview did. Running it again replaces the earlier dip.
/// </summary>
public static class AutoDuck
{
    /// <summary>Analysis window: 20 ms at 48 kHz.</summary>
    public const int WindowSamples = 960;
    public static readonly long WindowFlicks = Flicks.FromSamples(WindowSamples, TimelineAudioMixer.SampleRate);

    /// <summary>
    /// RMS level (dBFS) of the voice tracks alone, per 20 ms window from 0 to the end of the sequence.
    /// Every other audio track is muted for the analysis; nothing in <paramref name="project"/> changes.
    /// </summary>
    public static float[] VoiceLevels(Project project, Guid sequenceId, IReadOnlyCollection<Guid> voiceTracks,
        IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var p = ProjectJson.DeepClone(project);
        foreach (var m in p.Media) m.IsMissing = project.FindMedia(m.Id)?.IsMissing ?? false;
        var seq = p.Sequences.First(s => s.Id == sequenceId);
        foreach (var t in seq.AudioTracks) { t.Solo = false; t.Muted = !voiceTracks.Contains(t.Id); }

        long total = TimelineAudioMixer.SampleAt(seq.Duration);
        int windows = (int)((total + WindowSamples - 1) / WindowSamples);
        var levels = new float[windows];
        const int chunkWindows = 50;                                   // render 1 s at a time
        var buffer = new float[chunkWindows * WindowSamples * 2];
        using var mixer = new TimelineAudioMixer(p, sequenceId);
        for (int w0 = 0; w0 < windows; w0 += chunkWindows)
        {
            ct.ThrowIfCancellationRequested();
            int n = Math.Min(chunkWindows, windows - w0);
            var span = buffer.AsSpan(0, n * WindowSamples * 2);
            mixer.Render((long)w0 * WindowSamples, span);
            for (int w = 0; w < n; w++)
            {
                double sum = 0;
                var win = span.Slice(w * WindowSamples * 2, WindowSamples * 2);
                foreach (float x in win) sum += x * (double)x;
                double rms = Math.Sqrt(sum / win.Length);
                levels[w0 + w] = (float)(rms > 1e-9 ? 20 * Math.Log10(rms) : -180);
            }
            progress?.Report((w0 + n) / (double)windows);
        }
        return levels;
    }

    /// <summary>Where someone talks (timeline flicks), from <see cref="VoiceLevels"/>: short sounds dropped, short pauses bridged.</summary>
    public static List<(long Start, long End)> SpeechRegions(float[] levels, DuckSettings s)
    {
        var runs = new List<(long Start, long End)>();
        int i = 0;
        while (i < levels.Length)
        {
            if (levels[i] <= s.ThresholdDb) { i++; continue; }
            int j = i;
            while (j < levels.Length && levels[j] > s.ThresholdDb) j++;
            long a = i * WindowFlicks, b = j * WindowFlicks;
            if (b - a >= Flicks.FromSeconds(s.MinSpeechSeconds)) runs.Add((a, b));
            i = j;
        }
        // Bridge pauses shorter than the hold, and any too short for the music to come back up and go down again.
        long bridge = Flicks.FromSeconds(Math.Max(s.HoldSeconds, s.FadeUpSeconds + s.FadeDownSeconds));
        var merged = new List<(long Start, long End)>();
        foreach (var r in runs)
        {
            if (merged.Count > 0 && r.Start - merged[^1].End < bridge) merged[^1] = (merged[^1].Start, r.End);
            else merged.Add(r);
        }
        return merged;
    }

    /// <summary>The dip as (timeline time, dB offset) corners: 0 → duck over FadeDown before each region, back over FadeUp after.</summary>
    public static List<(long Time, double Db)> Envelope(IReadOnlyList<(long Start, long End)> regions, DuckSettings s)
    {
        long down = Flicks.FromSeconds(s.FadeDownSeconds), up = Flicks.FromSeconds(s.FadeUpSeconds);
        var pts = new List<(long Time, double Db)>();
        foreach (var (a, b) in regions)
        {
            pts.Add((a - down, 0));
            pts.Add((a, s.DuckDb));
            pts.Add((b, s.DuckDb));
            pts.Add((b + up, 0));
        }
        return pts;
    }

    /// <summary>The envelope's dB offset at timeline time <paramref name="t"/> (0 outside the dips).</summary>
    public static double OffsetAt(IReadOnlyList<(long Time, double Db)> env, long t)
    {
        if (env.Count == 0 || t <= env[0].Time || t >= env[^1].Time) return 0;
        int i = 0;
        while (i < env.Count - 1 && env[i + 1].Time <= t) i++;
        if (i >= env.Count - 1) return env[^1].Db;
        var (t0, v0) = env[i];
        var (t1, v1) = env[i + 1];
        return t1 == t0 ? v1 : v0 + (v1 - v0) * (t - t0) / (double)(t1 - t0);
    }

    /// <summary>
    /// Writes the dip onto a music clip as volume keyframes (linear in dB), on top of the clip's own level. The clip's
    /// earlier volume keyframes are replaced; its level is kept (the loudest of them, so re-ducking a ducked clip works).
    /// Returns true when the clip is ducked anywhere.
    /// </summary>
    public static bool ApplyToClip(Clip clip, IReadOnlyList<(long Time, double Db)> env)
    {
        var v = clip.GetOrCreateParam(ParamIds.Volume);
        double baseDb = v.IsAnimated ? v.Keyframes.Max(k => k.Value) : v.Value;
        var pts = new List<(long Time, double Db)> { (clip.Start, OffsetAt(env, clip.Start)) };
        pts.AddRange(env.Where(p => p.Time > clip.Start && p.Time < clip.End));
        pts.Add((clip.End, OffsetAt(env, clip.End)));

        // Drop corners that change nothing (flat between equal neighbours) and duplicates in time.
        var keep = new List<(long Time, double Db)>();
        for (int i = 0; i < pts.Count; i++)
        {
            if (keep.Count > 0 && pts[i].Time == keep[^1].Time) { keep[^1] = pts[i]; continue; }
            bool flat = keep.Count > 0 && i < pts.Count - 1 && keep[^1].Db == pts[i].Db && pts[i + 1].Db == pts[i].Db;
            if (!flat) keep.Add(pts[i]);
        }

        v.Keyframes.Clear();
        v.Value = baseDb;
        if (keep.All(p => p.Db == 0)) return false;
        foreach (var (t, db) in keep)
            v.Keyframes.Add(new Keyframe { Time = t - clip.Start, Value = Math.Round(baseDb + db, 3), Interp = Interpolation.Linear });
        return true;
    }
}
