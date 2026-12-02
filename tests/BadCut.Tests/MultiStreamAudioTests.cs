using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>
/// Files with several audio streams (OBS: mix / game / mic). Every stream must reach the timeline as its
/// own clip, and each clip must play ITS stream — the fixture's streams are different tones, so a mix-up
/// shows up as the wrong frequency.
/// </summary>
[Collection("media")]
public class MultiStreamAudioTests(MediaFixture fx)
{
    private static MediaAsset ThreeStreamAsset(Project p)
    {
        var m = new MediaAsset { Name = "rec.mp4", Path = "/nonexistent/rec.mp4", Kind = MediaKind.Video, HasVideo = true, HasAudio = true, Duration = Sec(10), Width = 1920, Height = 1080 };
        for (int i = 0; i < 3; i++) m.AudioStreams.Add(new AudioStreamInfo { Codec = "aac", Channels = 2, SampleRate = 48000, Title = i == 2 ? "Mic" : null });
        p.Media.Add(m);
        return m;
    }

    [Fact]
    public async Task Probe_FindsEveryAudioStream_WithTitles()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
        Assert.Equal(3, m.AudioStreamCount);
        Assert.Equal("Audio 1", m.AudioStreamLabel(0));     // MP4's default "SoundHandler" is not a title
        Assert.Equal("Mic", m.AudioStreamLabel(2));
        Assert.Contains("3 audio tracks", m.Summary);
        Assert.True(m.HasAudio);
    }

    [Fact]
    public void Place_PutsEachStreamOnItsOwnTrack_AllLinked()
    {
        var (p, seq, _) = ProjectWithMedia();
        var m = ThreeStreamAsset(p);
        int audioBefore = seq.AudioTracks.Count();
        var tracks = EditOps.AudioTracksFor(seq, null, m.AudioStreamCount);
        var clips = EditOps.PlaceMediaAllStreams(p, seq, m, Sec(1), seq.V1(), tracks);

        Assert.Equal(4, clips.Count);
        Assert.Single(clips.Select(c => c.LinkGroup).Distinct());
        Assert.NotNull(clips[0].LinkGroup);
        var audio = clips.Where(c => seq.FindTrackOf(c)!.Kind == TrackKind.Audio).ToList();
        Assert.Equal([0, 1, 2], audio.Select(c => c.AudioStream));
        Assert.Equal(3, audio.Select(c => seq.FindTrackOf(c)).Distinct().Count());
        Assert.Equal(Math.Max(audioBefore, 3), seq.AudioTracks.Count());
        Assert.EndsWith("· Mic", audio[2].Name);

        // Moving the video moves every audio stream with it.
        Assert.Equal(4, EditOps.WithLinked(seq, [clips[0]]).Count);
    }

    [Fact]
    public void Tracks_AreNamedAfterTheRecordingsStreams_UnlessAlreadyInUse()
    {
        var (p, seq, _) = ProjectWithMedia();
        var m = ThreeStreamAsset(p);
        var a = seq.AudioTracks.ToList();
        a[0].Clips.Add(new Clip { Name = "voice-over", Duration = Sec(1) });   // A1 busy: keeps its name

        var tracks = EditOps.AudioTracksFor(seq, null, m);
        Assert.Equal(a[0].Name, tracks[0].Name);
        Assert.Equal("Audio 2", tracks[1].Name);
        Assert.Equal("Mic", tracks[2].Name);

        // A single-stream file never renames tracks.
        var (_, seq2, single) = ProjectWithMedia();
        var before = seq2.AudioTracks.Select(t => t.Name).ToList();
        EditOps.AudioTracksFor(seq2, null, single);
        Assert.Equal(before, seq2.AudioTracks.Select(t => t.Name));
    }

    [Fact]
    public void AudioTracksFor_SkipsLockedTracks()
    {
        var (_, seq, _) = ProjectWithMedia();
        while (seq.AudioTracks.Count() < 3) EditOps.AddTrack(seq, TrackKind.Audio);
        var a = seq.AudioTracks.ToList();
        a[1].Locked = true;
        var picked = EditOps.AudioTracksFor(seq, a[0], 3);
        Assert.Equal(3, picked.Count);
        Assert.DoesNotContain(a[1], picked);
        Assert.Equal(a[0], picked[0]);
        Assert.Equal(a[2], picked[1]);
    }

    [Fact]
    public void OldProjects_WithoutStreamList_StillHaveOneStream_AndRoundTrip()
    {
        var (p, seq, m) = ProjectWithMedia();
        Assert.Empty(m.AudioStreams);
        Assert.Equal(1, m.AudioStreamCount);
        var m3 = ThreeStreamAsset(p);
        var clips = EditOps.PlaceMediaAllStreams(p, seq, m3, 0, seq.V1(), EditOps.AudioTracksFor(seq, null, 3));

        var loaded = ProjectJson.Deserialize(ProjectJson.Serialize(p));
        Assert.Equal(3, loaded.FindMedia(m3.Id)!.AudioStreamCount);
        Assert.Equal("Mic", loaded.FindMedia(m3.Id)!.AudioStreamLabel(2));
        Assert.Equal(clips.Select(c => c.AudioStream).OrderBy(x => x), loaded.ActiveSequence.AllClips.Select(c => c.AudioStream).OrderBy(x => x));
    }

    [Fact]
    public async Task Export_EachClipPlaysItsOwnStream()
    {
        if (fx.Tools == null) return;
        for (int s = 0; s < 3; s++)
        {
            var p = Project.CreateDefault("Multi");
            var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
            p.Media.Add(m);
            var seq = p.ActiveSequence;
            var clips = EditOps.PlaceMediaAllStreams(p, seq, m, 0, null, EditOps.AudioTracksFor(seq, null, 3));
            // Keep only stream s audible.
            foreach (var c in clips) seq.FindTrackOf(c)!.Muted = c.AudioStream != s;

            string outPath = Path.Combine(fx.Dir, "out", $"multi_{s}.wav");
            var job = new ExportJob(p, p.ActiveSequenceId, ExportPresets.Get("Audio only — WAV"), outPath, 0, seq.Duration);
            var res = await ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
            Assert.True(res.Success, res.Error);

            var samples = fx.Audio(outPath);
            Assert.InRange(MediaFixture.ToneFrequency(samples, 0.5, 2.5), MediaFixture.MultiTrackFreqs[s] * 0.97, MediaFixture.MultiTrackFreqs[s] * 1.03);
        }
    }

    [Fact]
    public async Task Export_StreamIndexPastEnd_IsSkippedNotACrash()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Replaced");
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60);     // one audio stream
        p.Media.Add(m);
        var seq = p.ActiveSequence;
        var clip = EditOps.PlaceMedia(p, seq, m, 0, null, seq.A1()).Single();
        clip.AudioStream = 2;                                          // as if "Replace media" lost streams
        string outPath = Path.Combine(fx.Dir, "out", "replaced.wav");
        var res = await ExportRunner.RunAsync(fx.Tools, new ExportJob(p, p.ActiveSequenceId, ExportPresets.Get("Audio only — WAV"), outPath, 0, seq.Duration), null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        Assert.True(fx.Audio(outPath).All(x => x == 0));
    }

    [Fact]
    public async Task Waveforms_ArePerStream()
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
        var cache = new MediaCache(Path.Combine(fx.Dir, "cache-multi"));
        for (int s = 0; s < 3; s++)
        {
            var peaks = await cache.GetWaveformAsync(fx.Tools, m, s);
            Assert.NotNull(peaks);
            Assert.InRange(peaks!.Skip(50).Take(150).Max(), MediaFixture.MultiTrackPeaks[s] * 0.8, MediaFixture.MultiTrackPeaks[s] * 1.25);
        }
        Assert.Null(await cache.GetWaveformAsync(fx.Tools, m, 3));
    }
}
