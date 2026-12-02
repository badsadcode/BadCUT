using BadCut.Core.Model;
using BadCut.Core.Time;

namespace BadCut.Timeline;

/// <summary>
/// Pure editing operations on the domain model. They do not know about undo — callers wrap
/// them in <see cref="BadCut.Core.History.EditHistory.Execute"/> or a transaction.
/// Locked tracks are never modified. All times are flicks.
/// </summary>
public static class EditOps
{
    /// <summary>Clips shorter than this are never produced by trims.</summary>
    public static long MinClipDuration(Project p) => p.FrameDuration;

    /// <summary>Available source length for a clip (null = unlimited, e.g. stills/titles).</summary>
    public static long? SourceDurationOf(Project p, Clip c)
    {
        if (c.Kind != ClipKind.Media) return null;
        var m = p.FindMedia(c.MediaId);
        if (m == null || m.Kind == MediaKind.Image || m.Duration <= 0) return null;
        return m.Duration;
    }

    public static bool IsLocked(Sequence seq, Clip c) => seq.FindTrackOf(c)?.Locked ?? true;

    /// <summary>Adds the link partners of every clip in the set.</summary>
    public static List<Clip> WithLinked(Sequence seq, IEnumerable<Clip> clips)
    {
        var set = new HashSet<Clip>(clips);
        var groups = set.Where(c => c.LinkGroup != null).Select(c => c.LinkGroup).ToHashSet();
        foreach (var c in seq.AllClips)
            if (c.LinkGroup != null && groups.Contains(c.LinkGroup)) set.Add(c);
        return set.ToList();
    }

    // ------------------------------------------------------------------ placement

    public static Clip AddClip(Sequence seq, Track track, Clip clip)
    {
        if (track.Locked) throw new InvalidOperationException($"Track '{track.Name}' is locked.");
        track.Clips.Add(clip);
        track.SortClips();
        return clip;
    }

    /// <summary>
    /// Creates clip(s) for a media asset at <paramref name="start"/>: video (+ linked audio of the FIRST
    /// audio stream if an audio track is given) or audio only. Returns all created clips.
    /// </summary>
    public static List<Clip> PlaceMedia(Project p, Sequence seq, MediaAsset media, long start, Track? videoTrack, Track? audioTrack, long? stillDuration = null) =>
        PlaceMediaAllStreams(p, seq, media, start, videoTrack, audioTrack == null ? [] : [audioTrack], stillDuration);

    /// <summary>
    /// Creates clip(s) for a media asset at <paramref name="start"/>: a video clip plus one audio clip per
    /// audio stream, stream i going to <paramref name="audioTracks"/>[i] (streams without a track are
    /// skipped, as are locked tracks). Everything created is linked. Returns all created clips.
    /// <paramref name="range"/> (source flicks, from the Trimmer) places only that part of the file.
    /// </summary>
    public static List<Clip> PlaceMediaAllStreams(Project p, Sequence seq, MediaAsset media, long start, Track? videoTrack, IReadOnlyList<Track> audioTracks,
        long? stillDuration = null, TrimRange? range = null)
    {
        var created = new List<Clip>();
        long fd = p.FrameDuration;
        start = Math.Max(0, FrameRates.SnapToFrame(start, p.Settings.FrameRate));
        long sourceIn = 0;
        long dur = media.Kind == MediaKind.Image
            ? stillDuration ?? Flicks.PerSecond * 5
            : FrameRates.SnapToFrame(media.Duration, p.Settings.FrameRate);
        if (range is { } r && media.Kind != MediaKind.Image)
        {
            var c = r.Clamp(media.Duration);
            sourceIn = c.In;
            dur = FrameRates.SnapToFrame(c.Length, p.Settings.FrameRate);
        }
        if (dur < fd) dur = fd;

        if (media.Kind != MediaKind.Audio && videoTrack != null && !videoTrack.Locked)
            created.Add(AddClip(seq, videoTrack, new Clip { MediaId = media.Id, Name = media.Name, Start = start, Duration = dur, SourceIn = sourceIn }));
        int streams = media.AudioStreamCount;
        for (int i = 0; i < streams && i < audioTracks.Count; i++)
        {
            if (audioTracks[i].Locked) continue;
            string name = streams > 1 ? $"{media.Name} · {media.AudioStreamLabel(i)}" : media.Name;
            created.Add(AddClip(seq, audioTracks[i], new Clip { MediaId = media.Id, AudioStream = i, Name = name, Start = start, Duration = dur, SourceIn = sourceIn }));
        }
        if (created.Count > 1)
        {
            var link = Guid.NewGuid();
            foreach (var c in created) c.LinkGroup = link;
        }
        return created;
    }

    /// <summary>
    /// <paramref name="count"/> unlocked audio tracks for placing a multi-stream file: <paramref name="first"/>
    /// (or the first unlocked audio track) and the unlocked ones below it, adding tracks when there are not enough.
    /// </summary>
    public static List<Track> AudioTracksFor(Sequence seq, Track? first, int count)
    {
        var result = new List<Track>();
        if (count <= 0) return result;
        var audio = seq.AudioTracks.ToList();
        int from = first != null && first.Kind == TrackKind.Audio && !first.Locked ? audio.IndexOf(first) : audio.FindIndex(t => !t.Locked);
        if (from >= 0)
            result.AddRange(audio.Skip(from).Where(t => !t.Locked).Take(count));
        while (result.Count < count) result.Add(AddTrack(seq, TrackKind.Audio));
        return result;
    }

    /// <summary>
    /// Audio tracks for every stream of <paramref name="media"/> (see the count overload). For a multi-stream
    /// recording, each EMPTY target track (new or existing) is renamed after its stream ("Mic", "Audio 2"…);
    /// tracks that already hold clips keep their names.
    /// </summary>
    public static List<Track> AudioTracksFor(Sequence seq, Track? first, MediaAsset media)
    {
        var tracks = AudioTracksFor(seq, first, media.AudioStreamCount);
        if (media.AudioStreamCount > 1)
            for (int i = 0; i < tracks.Count; i++)
                if (tracks[i].Clips.Count == 0) tracks[i].Name = media.AudioStreamLabel(i);
        return tracks;
    }

    /// <summary>Overwrite-style placement: everything under the new clip's range on that track is trimmed/split/removed.</summary>
    public static void ClearRange(Project p, Track track, long from, long to, Clip? except = null)
    {
        if (track.Locked || to <= from) return;
        foreach (var c in track.Clips.Where(c => c != except && c.End > from && c.Start < to).ToList())
        {
            if (c.Start >= from && c.End <= to) { track.Clips.Remove(c); continue; }
            if (c.Start < from && c.End > to)
            {
                var right = SplitClip(track, c, to);
                if (right != null) TrimStart(p, right, to);
                TrimEnd(p, c, from);
                continue;
            }
            if (c.Start < from) TrimEnd(p, c, from);
            else TrimStart(p, c, to);
        }
        track.SortClips();
    }

    // ------------------------------------------------------------------ split

    /// <summary>Splits a single clip at <paramref name="t"/>. Returns the new right-hand clip or null.</summary>
    public static Clip? SplitClip(Track track, Clip c, long t)
    {
        if (track.Locked || t <= c.Start || t >= c.End) return null;
        long leftDur = t - c.Start;
        long leftSrc = (long)Math.Round(leftDur * c.Speed, MidpointRounding.AwayFromZero);
        long totalSrc = c.SourceLength;

        var right = c.CloneWithNewId();
        right.Start = t;
        right.Duration = c.End - t;
        right.FadeIn = 0;
        foreach (var kv in right.Params) kv.Value.ShiftKeyframes(-leftDur);

        if (c.Reverse)
        {
            right.SourceIn = c.SourceIn;                       // right shows the earliest source
            c.SourceIn = c.SourceIn + Math.Max(0, totalSrc - leftSrc);
        }
        else
        {
            right.SourceIn = c.SourceIn + leftSrc;
        }
        c.Duration = leftDur;
        c.FadeOut = 0;
        c.FadeIn = Math.Min(c.FadeIn, c.Duration);
        right.FadeOut = Math.Min(right.FadeOut, right.Duration);

        track.Clips.Add(right);
        track.SortClips();
        return right;
    }

    /// <summary>
    /// Split at playhead (S). Splits the given clips (or every unlocked clip under the playhead if none given),
    /// including link partners. Right halves of a linked pair share a fresh link group.
    /// </summary>
    /// <param name="includeLinked">False when grouping is ignored: only the given clips split, and each right
    /// half stays in its clip's group (the unsplit partners still span both halves).</param>
    public static List<Clip> Split(Sequence seq, long t, IEnumerable<Clip>? clips = null, bool includeLinked = true)
    {
        var targets = clips == null
            ? seq.Tracks.Where(tr => !tr.Locked).SelectMany(tr => tr.Clips.Where(c => c.Contains(t)))
            : (includeLinked ? WithLinked(seq, clips) : clips.ToList()).Where(c => c.Contains(t));
        var newGroups = new Dictionary<Guid, Guid>();
        var rights = new List<Clip>();
        foreach (var c in targets.ToList())
        {
            var track = seq.FindTrackOf(c);
            if (track == null) continue;
            var r = SplitClip(track, c, t);
            if (r == null) continue;
            if (c.LinkGroup is Guid g && includeLinked)
            {
                if (!newGroups.TryGetValue(g, out var ng)) newGroups[g] = ng = Guid.NewGuid();
                r.LinkGroup = ng;
            }
            rights.Add(r);
        }
        return rights;
    }

    // ------------------------------------------------------------------ trims

    /// <summary>Moves the clip's left edge to <paramref name="newStart"/> keeping content anchored (source in moves too).</summary>
    public static void TrimStart(Project p, Clip c, long newStart)
    {
        long min = MinClipDuration(p);
        newStart = Math.Min(newStart, c.End - min);
        long delta = newStart - c.Start;
        long? srcDur = SourceDurationOf(p, c);
        if (!c.Reverse)
        {
            // Can't reveal source before 0.
            long minDelta = -(long)Math.Floor(c.SourceIn / c.Speed);
            delta = Math.Max(delta, minDelta);
        }
        else if (srcDur is long sd)
        {
            long maxExtraSrc = sd - (c.SourceIn + c.SourceLength);
            long minDelta = -(long)Math.Floor(maxExtraSrc / c.Speed);
            delta = Math.Max(delta, minDelta);
        }
        if (Math.Max(0, c.Start + delta) != c.Start + delta) delta = -c.Start;
        long srcDelta = (long)Math.Round(delta * c.Speed, MidpointRounding.AwayFromZero);
        if (!c.Reverse) c.SourceIn += srcDelta;
        c.Start += delta;
        c.Duration -= delta;
        foreach (var kv in c.Params) kv.Value.ShiftKeyframes(-delta);
        ClampFades(c);
    }

    /// <summary>Moves the clip's right edge to <paramref name="newEnd"/>, limited by available source.</summary>
    public static void TrimEnd(Project p, Clip c, long newEnd)
    {
        long min = MinClipDuration(p);
        long dur = Math.Max(min, newEnd - c.Start);
        long? srcDur = SourceDurationOf(p, c);
        if (srcDur is long sd)
        {
            long availableSrc = c.Reverse ? c.SourceIn + c.SourceLength : sd - c.SourceIn;
            if (c.Reverse)
            {
                // Extending a reversed clip reveals earlier source: SourceIn moves down.
                long maxDur = (long)Math.Floor((c.SourceIn + c.SourceLength) / c.Speed);
                dur = Math.Min(dur, maxDur);
                long newSrcLen = (long)Math.Round(dur * c.Speed, MidpointRounding.AwayFromZero);
                c.SourceIn = c.SourceIn + c.SourceLength - newSrcLen;
            }
            else if (!c.Loop)
            {
                dur = Math.Min(dur, (long)Math.Floor(availableSrc / c.Speed));
            }
            // else: looping clips may extend past the end of the media; it wraps (Vegas behaviour).
        }
        c.Duration = Math.Max(min, dur);
        ClampFades(c);
    }

    private static void ClampFades(Clip c)
    {
        c.FadeIn = Math.Clamp(c.FadeIn, 0, c.Duration);
        c.FadeOut = Math.Clamp(c.FadeOut, 0, c.Duration - c.FadeIn);
    }

    /// <summary>Ctrl-drag edge in Vegas: change duration by changing speed (source range stays the same).</summary>
    public static void StretchEnd(Project p, Clip c, long newEnd)
    {
        // Stills, titles and solids have no "source speed": stretching them is just a trim.
        if (!HasPlaybackRate(p, c)) { TrimEnd(p, c, newEnd); return; }
        long src = c.SourceLength;
        long dur = Math.Max(MinClipDuration(p), newEnd - c.Start);
        SetSpeed(p, c, src / (double)dur);
    }

    /// <summary>True for clips whose speed means something (video/audio media), false for stills, titles, solids.</summary>
    public static bool HasPlaybackRate(Project p, Clip c) => SourceDurationOf(p, c) != null;

    public const double MinSpeed = 0.05;
    public const double MaxSpeed = 20.0;

    /// <summary>Sets playback rate keeping the same source range; duration changes accordingly.</summary>
    public static void SetSpeed(Project p, Clip c, double speed)
    {
        if (!HasPlaybackRate(p, c)) return;
        speed = Math.Clamp(speed, MinSpeed, MaxSpeed);
        long src = c.SourceLength;
        c.Speed = speed;
        c.Duration = Math.Max(MinClipDuration(p), FrameRates.SnapToFrame((long)Math.Round(src / speed), p.Settings.FrameRate));
        // Never consume more source than exists after rounding.
        if (SourceDurationOf(p, c) is long sd && !c.Reverse && !c.Loop && c.SourceIn + c.SourceLength > sd)
            c.Duration = Math.Max(MinClipDuration(p), (long)Math.Floor((sd - c.SourceIn) / speed));
        ClampFades(c);
    }

    // ------------------------------------------------------------------ advanced trims

    /// <summary>Slip: change which part of the source is shown without moving the clip.</summary>
    public static void Slip(Project p, Clip c, long sourceDelta)
    {
        long? sd = SourceDurationOf(p, c);
        if (sd is long d && c.Loop && !c.Reverse && c.SourceLength >= d)
        {
            // Looping clip longer than its media: slipping just rotates where the loop starts.
            c.SourceIn = ((c.SourceIn + sourceDelta) % d + d) % d;
            return;
        }
        long max = sd is long d2 ? Math.Max(0, d2 - c.SourceLength) : long.MaxValue;
        c.SourceIn = Math.Clamp(c.SourceIn + sourceDelta, 0, max);
    }

    /// <summary>Roll: move the cut between two adjacent clips; total duration is unchanged.</summary>
    public static void Roll(Project p, Clip left, Clip right, long newCut)
    {
        long min = MinClipDuration(p);
        newCut = Math.Clamp(newCut, left.Start + min, right.End - min);
        TrimEnd(p, left, newCut);
        long actualCut = left.End;
        TrimStart(p, right, actualCut);
        // If the right clip could not reach (source limit), pull the left edit back to stay gapless.
        if (right.Start != left.End) TrimEnd(p, left, right.Start);
    }

    /// <summary>Slide: move a clip between its neighbours, trimming them so nothing else moves.</summary>
    public static void Slide(Project p, Track track, Clip c, long delta)
    {
        int i = track.Clips.IndexOf(c);
        var prev = i > 0 ? track.Clips[i - 1] : null;
        var next = i < track.Clips.Count - 1 ? track.Clips[i + 1] : null;
        long min = MinClipDuration(p);
        if (prev != null) delta = Math.Max(delta, prev.Start + min - c.Start);
        if (next != null) delta = Math.Min(delta, next.End - min - c.End);
        if (prev == null) delta = Math.Max(delta, -c.Start);
        if (prev != null && prev.End == c.Start) TrimEnd(p, prev, c.Start + delta);
        if (next != null && next.Start == c.End) TrimStart(p, next, c.End + delta);
        c.Start += delta;
        track.SortClips();
    }

    // ------------------------------------------------------------------ move / delete / ripple

    /// <summary>Moves clips in time (and optionally to other tracks of the same kind). Locked clips are skipped.</summary>
    public static void Move(Sequence seq, IEnumerable<Clip> clips, long delta)
    {
        var list = clips.Where(c => !IsLocked(seq, c)).ToList();
        if (list.Count == 0) return;
        long minStart = list.Min(c => c.Start);
        if (minStart + delta < 0) delta = -minStart;
        foreach (var c in list) c.Start += delta;
        foreach (var t in seq.Tracks) t.SortClips();
    }

    public static void MoveToTrack(Sequence seq, Clip c, Track target)
    {
        var from = seq.FindTrackOf(c);
        if (from == null || from == target || target.Locked || from.Locked || from.Kind != target.Kind) return;
        from.Clips.Remove(c);
        target.Clips.Add(c);
        target.SortClips();
    }

    public static void Delete(Sequence seq, IEnumerable<Clip> clips)
    {
        foreach (var c in clips.ToList())
        {
            var t = seq.FindTrackOf(c);
            if (t != null && !t.Locked) t.Clips.Remove(c);
        }
    }

    public enum RippleScope { AffectedTracks, AllTracks }

    /// <summary>
    /// Deletes clips and closes the gaps they leave. Only time ranges where the deleted clips were
    /// are closed. Scope decides which tracks shift; locked tracks never move (that is the protection).
    /// </summary>
    public static void RippleDelete(Sequence seq, IEnumerable<Clip> clips, RippleScope scope = RippleScope.AllTracks)
    {
        var list = clips.Where(c => !IsLocked(seq, c)).ToList();
        if (list.Count == 0) return;
        var affected = list.Select(c => seq.FindTrackOf(c)!).Distinct().ToList();
        var ranges = MergeRanges(list.Select(c => (c.Start, c.End)));
        Delete(seq, list);
        var shiftTracks = scope == RippleScope.AllTracks ? seq.Tracks : affected;
        foreach (var (a, b) in ranges.OrderByDescending(r => r.Item1))
            CloseGap(seq, shiftTracks, a, b - a);
    }

    /// <summary>Shifts everything starting at/after <paramref name="at"/> left by <paramref name="length"/>.</summary>
    public static void CloseGap(Sequence seq, IEnumerable<Track> tracks, long at, long length)
    {
        foreach (var t in tracks.Where(t => !t.Locked))
            foreach (var c in t.Clips.Where(c => c.Start >= at))
                c.Start = Math.Max(0, c.Start - length);
        foreach (var m in seq.Markers.Where(m => m.Position >= at)) m.Position = Math.Max(at, m.Position - length);
    }

    /// <summary>Ripple insert: opens a gap at <paramref name="at"/> by pushing later clips right.</summary>
    public static void InsertGap(Sequence seq, IEnumerable<Track> tracks, long at, long length)
    {
        foreach (var t in tracks.Where(t => !t.Locked))
            foreach (var c in t.Clips.Where(c => c.Start >= at))
                c.Start += length;
        foreach (var m in seq.Markers.Where(m => m.Position >= at)) m.Position += length;
    }

    /// <summary>Duplicates clips right after the selection's end (preserving relative layout and linkage).</summary>
    public static List<Clip> Duplicate(Sequence seq, IEnumerable<Clip> clips)
    {
        var list = WithLinked(seq, clips).Where(c => !IsLocked(seq, c)).ToList();
        if (list.Count == 0) return [];
        long offset = list.Max(c => c.End) - list.Min(c => c.Start);
        return PasteCopies(seq, list.Select(c => (seq.FindTrackOf(c)!, c)), offset);
    }

    /// <summary>Places copies of (track, clip) pairs shifted by offset. Link groups are remapped consistently.</summary>
    public static List<Clip> PasteCopies(Sequence seq, IEnumerable<(Track Track, Clip Clip)> items, long offset)
    {
        var map = new Dictionary<Guid, Guid>();
        var result = new List<Clip>();
        foreach (var (track, src) in items)
        {
            if (track.Locked) continue;
            var copy = src.CloneWithNewId();
            copy.Start = Math.Max(0, src.Start + offset);
            if (src.LinkGroup is Guid g)
            {
                if (!map.TryGetValue(g, out var ng)) map[g] = ng = Guid.NewGuid();
                copy.LinkGroup = ng;
            }
            track.Clips.Add(copy);
            track.SortClips();
            result.Add(copy);
        }
        return result;
    }

    public static void Unlink(Sequence seq, IEnumerable<Clip> clips)
    {
        foreach (var c in WithLinked(seq, clips)) c.LinkGroup = null;
    }

    public static void Group(IEnumerable<Clip> clips)
    {
        var g = Guid.NewGuid();
        foreach (var c in clips) c.LinkGroup = g;
    }

    /// <summary>Sets a fade length, respecting the clip duration and the opposite fade.</summary>
    public static void SetFadeIn(Clip c, long length) => c.FadeIn = Math.Clamp(length, 0, c.Duration - c.FadeOut);
    public static void SetFadeOut(Clip c, long length) => c.FadeOut = Math.Clamp(length, 0, c.Duration - c.FadeIn);

    public static List<(long, long)> MergeRanges(IEnumerable<(long Start, long End)> ranges)
    {
        var result = new List<(long, long)>();
        foreach (var r in ranges.OrderBy(r => r.Start))
        {
            if (result.Count > 0 && r.Start <= result[^1].Item2)
                result[^1] = (result[^1].Item1, Math.Max(result[^1].Item2, r.End));
            else
                result.Add((r.Start, r.End));
        }
        return result;
    }

    // ------------------------------------------------------------------ markers & tracks

    public static Marker AddMarker(Sequence seq, long position, string? name = null)
    {
        var m = new Marker { Position = position, Name = name ?? $"Marker {seq.Markers.Count + 1}" };
        seq.Markers.Add(m);
        seq.Markers.Sort((a, b) => a.Position.CompareTo(b.Position));
        return m;
    }

    public static Track AddTrack(Sequence seq, TrackKind kind, string? name = null)
    {
        int count = seq.Tracks.Count(t => t.Kind == kind);
        var track = new Track
        {
            Kind = kind,
            Name = name ?? (kind == TrackKind.Video ? $"Video {count + 1}" : $"Audio {count + 1}"),
            Color = kind == TrackKind.Video ? "#5B8CFF" : "#3FBF7F",
            Height = kind == TrackKind.Video ? 56 : 44,
        };
        if (kind == TrackKind.Video)
        {
            // New video tracks go on top (like Vegas).
            seq.Tracks.Insert(0, track);
        }
        else
        {
            seq.Tracks.Add(track);
        }
        return track;
    }
}
