using System.Buffers.Binary;
using BadCut.Core.Model;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Stems (one file per audio track) and "Extract audio" (one file per stream of a recording).</summary>
[Collection("media")]
public class StemsTests(MediaFixture fx)
{
    private async Task<float[]> ReadPcmAsync(string path)
    {
        var r = await fx.Tools!.RunFfmpegAsync(["-v", "error", "-i", path, "-f", "f32le", "-acodec", "pcm_f32le", "-ac", "2", "-ar", "48000", "pipe:1"], default, binaryStdout: true);
        var b = r.StdOutBytes!;
        var f = new float[b.Length / 4];
        for (int i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(i * 4));
        return f;
    }

    [Fact]
    public async Task Stems_AddUpToTheMix()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Stems test");
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Wav));
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Red));
        var s = p.ActiveSequence;
        var a1 = s.A1(); var a2 = s.AudioTracks.Skip(1).First(); var a3 = s.AudioTracks.Skip(2).First();
        var music = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, a2).Single();
        music.GetOrCreateParam(ParamIds.Volume).Value = -6;
        EditOps.PlaceMedia(p, s, p.Media[1], Sec(1), null, a1);
        a1.Pan = -0.5;
        a3.Muted = false;                                                   // empty track: no stem

        var prof = ExportPresets.Get("Audio only — WAV");
        prof.Container = ContainerFormat.Wav; prof.AudioCodec = AudioCodec.Pcm;
        string dir = Path.Combine(fx.Dir, "out", "stems");
        var mix = new ExportJob(p, s.Id, prof, Path.Combine(dir, "song.wav"), 0, s.Duration) { AllowOverwrite = true };
        var jobs = Stems.Expand(p, mix, AudioFiles.MixAndStems);
        Assert.Equal(["song.wav", "song - A1 Dialogue.wav", "song - A2 Music.wav"], jobs.Select(j => Path.GetFileName(j.OutputPath)));

        var files = new List<float[]>();
        foreach (var j in jobs)
        {
            var res = await ExportRunner.RunAsync(fx.Tools, j, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
            Assert.True(res.Success, res.Error);
            files.Add(await ReadPcmAsync(res.OutputPath!));
        }
        var (whole, dlg, mus) = (files[0], files[1], files[2]);
        Assert.Equal(whole.Length, dlg.Length);
        double maxDiff = 0, energy = 0;
        for (int i = 0; i < whole.Length; i++)
        {
            maxDiff = Math.Max(maxDiff, Math.Abs(whole[i] - (dlg[i] + mus[i])));
            energy += dlg[i] * (double)dlg[i];
        }
        Assert.True(energy > 1, "the dialogue stem is silent");
        Assert.True(maxDiff < 2.5e-4, $"stems don't sum to the mix: max |Δ| {maxDiff}");   // 16-bit WAV rounding, three files
        Assert.True(dlg.Take(48000 * 2).All(x => Math.Abs(x) < 1e-6));                 // the dialogue starts at 1 s
    }

    [Fact]
    public void Stems_SkipEmptyAndMutedTracks_AndDropLoudnessNormalization()
    {
        var p = Project.CreateDefault("x");
        var s = p.ActiveSequence;
        var m = new MediaAsset { Kind = MediaKind.Audio, HasAudio = true, Duration = Sec(5), Name = "a.wav", Path = "a.wav" };
        p.Media.Add(m);
        EditOps.PlaceMedia(p, s, m, 0, null, s.A1());
        var a2 = s.AudioTracks.Skip(1).First();
        EditOps.PlaceMedia(p, s, m, 0, null, a2);
        a2.Muted = true;
        var prof = ExportPresets.Get("Audio only — MP3");
        prof.NormalizeLufs = -14; prof.LimitPeaks = true;
        var jobs = Stems.Expand(p, new ExportJob(p, s.Id, prof, "C:/x/mix.mp3", 0, s.Duration), AudioFiles.Stems);
        var stem = Assert.Single(jobs);
        Assert.Null(stem.Profile.NormalizeLufs);
        Assert.False(stem.Profile.LimitPeaks);
        var seq = stem.Snapshot.ActiveSequence;
        Assert.False(seq.A1().Muted);
        Assert.All(seq.AudioTracks.Skip(1), t => Assert.True(t.Muted));
    }

    [Theory]
    [InlineData(ExtractFormat.Original, ".m4a")]
    [InlineData(ExtractFormat.Wav, ".wav")]
    [InlineData(ExtractFormat.Mp3, ".mp3")]
    public async Task ExtractAudio_WritesEveryStreamOfAnObsRecording(ExtractFormat format, string ext)
    {
        if (fx.Tools == null) return;
        var m = await MediaProbe.ProbeAsync(fx.Tools, fx.MultiTrack);
        Assert.True(m.AudioStreamCount >= 3);
        string dir = Path.Combine(fx.Dir, "out", "extract_" + format);
        var files = await AudioExtractor.RunAsync(fx.Tools, m, format, dir, overwrite: true);
        Assert.Equal(m.AudioStreamCount, files.Count);
        Assert.All(files, f => { Assert.EndsWith(ext, f); Assert.True(new FileInfo(f).Length > 1000); });
        Assert.Empty(Directory.GetFiles(dir, "*.partial*"));
        // Each file holds its own stream: the fixture's streams are sines of different pitches.
        var probes = await Task.WhenAll(files.Select(f => MediaProbe.ProbeAsync(fx.Tools, f)));
        Assert.All(probes, pr => Assert.InRange(pr.Duration, Sec(1), Sec(30)));
        Assert.Equal(files.Count, files.Distinct().Count());
        await Assert.ThrowsAsync<IOException>(() => AudioExtractor.RunAsync(fx.Tools, m, format, dir, overwrite: false));
    }
}
