using System.Buffers.Binary;
using System.Globalization;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Decode;
using BadCut.Export;
using BadCut.Media;
using BadCut.Playback;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>
/// Milestone 2 step 5: the live mixer must sound like the export. Each case mixes a timeline in-process and compares
/// it, sample by sample, with the exporter's WAV of the same timeline (16-bit, so ±3e-5 is just quantization).
/// </summary>
[Collection("media")]
public class AudioMixerTests(MediaFixture fx)
{
    private bool Ready() => fx.Tools != null && NativeFfmpeg.TryInitialize();

    private async Task<(Project P, Sequence S)> ProjectAsync(params string[] files)
    {
        var p = Project.CreateDefault("Mixer test");
        foreach (var f in files) p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools!, f));
        return (p, p.ActiveSequence);
    }

    private async Task<float[]> ExportAsync(Project p, string name)
    {
        var prof = ExportPresets.Get("Audio only — WAV");
        string outPath = Path.Combine(fx.Dir, "out", "mix_" + name + prof.Extension);
        if (File.Exists(outPath)) File.Delete(outPath);
        var res = await ExportRunner.RunAsync(fx.Tools!, new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, p.ActiveSequence.Duration), null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        var r = await fx.Tools!.RunFfmpegAsync(["-v", "error", "-i", outPath, "-f", "f32le", "-acodec", "pcm_f32le", "-ac", "2", "pipe:1"], default, binaryStdout: true);
        var b = r.StdOutBytes!;
        var f = new float[b.Length / 4];
        for (int i = 0; i < f.Length; i++) f[i] = BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(i * 4));
        return f;
    }

    /// <summary>Mixes the whole sequence in uneven blocks (as a sound card asks), to exercise streaming too.</summary>
    private static float[] Mix(Project p, int frames)
    {
        using var mixer = new TimelineAudioMixer(p, p.ActiveSequenceId);
        var all = new float[frames * 2];
        var rng = new Random(5);
        for (int at = 0; at < frames;)
        {
            int n = Math.Min(frames - at, 300 + rng.Next(1500));
            mixer.Render(at, all.AsSpan(at * 2, n * 2));
            at += n;
        }
        return all;
    }

    private async Task AssertMixMatchesExport(Project p, string name, double limit = 1e-3)
    {
        var exported = await ExportAsync(p, name);
        var mixed = Mix(p, exported.Length / 2);
        double maxDiff = 0, sumSq = 0, sig = 0; int worst = 0;
        for (int i = 0; i < exported.Length; i++)
        {
            double d = Math.Abs(exported[i] - mixed[i]);
            if (d > maxDiff) { maxDiff = d; worst = i / 2; }
            sumSq += d * d; sig += exported[i] * (double)exported[i];
        }
        Assert.True(sig > exported.Length * 1e-4, $"{name}: the export is (nearly) silent, so this comparison would prove nothing");
        string numbers = sumSq == 0
            ? "bit-identical"
            : $"max |Δ| {maxDiff.ToString("0.000000", CultureInfo.InvariantCulture)} at {worst / 48000.0:0.0000} s, error {(10 * Math.Log10(sumSq / sig)).ToString("0.0", CultureInfo.InvariantCulture)} dB below the signal";
        Console.WriteLine($"[mix vs export] {name}: {numbers}");
        Assert.True(maxDiff < limit, $"{name}: live mix differs from export — {numbers}");
    }

    /// <summary>The effects must really change the sound, or matching the export would prove nothing.</summary>
    private static void AssertEffectsChangeTheSound(Project p, string name, double atLeast = 0.01)
    {
        const int frames = 48000 * 4;
        var with = Mix(p, frames);
        var hosts = p.ActiveSequence.Tracks.SelectMany(t => t.Clips).Concat(p.ActiveSequence.Tracks.Select(t => t.FxHost).OfType<Clip>()).ToList();
        foreach (var e in hosts.SelectMany(h => h.Effects)) e.Enabled = false;
        var without = Mix(p, frames);
        foreach (var e in hosts.SelectMany(h => h.Effects)) e.Enabled = true;
        double max = 0;
        for (int i = 0; i < with.Length; i++) max = Math.Max(max, Math.Abs(with[i] - without[i]));
        Assert.True(max > atLeast, $"{name}: the effects barely change the sound (max |Δ| {max:0.0000}), so the test proves little");
    }

    private static void Fx(Clip host, string type, params (string Key, double Value)[] values)
    {
        var fx = Effects.Add(host, type);
        foreach (var (k, v) in values) host.GetOrCreateParam(fx.ParamId(k)).Value = v;
    }

    [Fact]
    public async Task ClipEq_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var c = EditOps.PlaceMedia(p, s, p.Media[0], Sec(0.2), null, s.A1()).Single();
        Fx(c, Effects.Eq, ("lowcut", 120), ("bass", 6), ("mid", -4), ("midfreq", 2000), ("treble", 5));
        c.GetOrCreateParam(ParamIds.Volume).Value = -3;                       // effects come before the volume
        AssertEffectsChangeTheSound(p, "fx_eq");
        await AssertMixMatchesExport(p, "fx_eq");
    }

    [Fact]
    public async Task ClipCompressor_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        Fx(c, Effects.Compressor, ("threshold", -24), ("ratio", 4), ("attack", 5), ("release", 120), ("makeup", 6));
        AssertEffectsChangeTheSound(p, "fx_compressor");
        await AssertMixMatchesExport(p, "fx_compressor");
    }

    [Fact]
    public async Task ClipGate_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Sync);                             // beeps with silence between: the gate opens and closes
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single(x => x.MediaId == p.Media[0].Id && s.FindTrackOf(x)!.Kind == TrackKind.Audio);
        Fx(c, Effects.Gate, ("threshold", -30), ("reduction", -40), ("attack", 2), ("release", 80));
        AssertEffectsChangeTheSound(p, "fx_gate");
        await AssertMixMatchesExport(p, "fx_gate");
    }

    [Fact]
    public async Task TrackEffects_OnTheTracksMix_MatchExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Red, fx.Blue);                      // two clips, overlapping (a crossfade)
        EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1());
        EditOps.PlaceMedia(p, s, p.Media[1], Sec(2), null, s.A1());
        var host = TrackEffects.Host(s.A1());
        Fx(host, Effects.Eq, ("bass", -6), ("treble", 4));
        Fx(host, Effects.Compressor, ("threshold", -20), ("ratio", 3), ("makeup", 3));
        AssertEffectsChangeTheSound(p, "fx_track");
        await AssertMixMatchesExport(p, "fx_track");
    }

    [Fact]
    public async Task VolumePanFades_MatchExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var a1 = s.A1();
        a1.VolumeDb = 2; a1.Pan = 0.25;
        var c = EditOps.PlaceMedia(p, s, p.Media[0], Sec(0.37), null, a1).Single();
        c.GetOrCreateParam(ParamIds.Volume).Value = -6;
        c.GetOrCreateParam(ParamIds.Pan).Value = 0.15;
        c.FadeCurve = FadeCurve.Smooth;
        EditOps.SetFadeIn(c, Sec(0.5));
        EditOps.SetFadeOut(c, Sec(0.3));
        await AssertMixMatchesExport(p, "volume_pan_fades");
    }

    [Fact]
    public async Task LinearAndEqualPowerFades_MatchExport()
    {
        if (!Ready()) return;
        foreach (var curve in new[] { FadeCurve.Linear, FadeCurve.EqualPower })
        {
            var (p, s) = await ProjectAsync(fx.Wav);
            var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
            c.FadeCurve = curve;
            EditOps.SetFadeIn(c, Sec(1.1));
            EditOps.SetFadeOut(c, Sec(0.7));
            await AssertMixMatchesExport(p, "fades_" + curve);
        }
    }

    [Fact]
    public async Task Crossfade_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Red, fx.Blue);                      // AAC 200 Hz, then 300 Hz
        EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1());
        EditOps.PlaceMedia(p, s, p.Media[1], Sec(2), null, s.A1());           // 1 s overlap
        await AssertMixMatchesExport(p, "crossfade");
    }

    [Fact]
    public async Task ResampledSource_TrimmedStart_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Ntsc);                              // 44.1 kHz FLAC in MKV
        var c = EditOps.PlaceMedia(p, s, p.Media[0], Sec(0.25), null, s.A1()).Single();
        EditOps.TrimStart(p, c, Sec(1.6));                                     // source starts 1.35 s in
        await AssertMixMatchesExport(p, "resampled_trimmed");
    }

    [Fact]
    public async Task Meters_ReadEachTrackAndTheMaster()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.MultiTrack);                       // sines at 0.125, 0.25 and 0.5 (the "Mic")
        var tracks = EditOps.AudioTracksFor(s, null, 3);
        EditOps.PlaceMediaAllStreams(p, s, p.Media[0], 0, null, tracks);
        tracks[1].Muted = true;
        var meters = new MixMeters();
        using var mixer = new TimelineAudioMixer(p, p.ActiveSequenceId) { Meters = meters };
        var block = new float[1024 * 2];
        for (long at = 0; at < 48000 * 7 / 2; at += 1024) mixer.Render(at, block); // 3.5 s (short-term loudness needs 3), like the feeder

        var b = meters.At(48000)!;                                              // the block holding second 1
        Assert.True(b.Sample <= 48000 && 48000 < b.Sample + b.Frames);
        float Peak(int t) => b.Peak[b.IndexOf(tracks[t].Id) * 2];
        float Rms(int t) => b.Rms[b.IndexOf(tracks[t].Id) * 2];
        // The streams are mono: each reaches the stereo mix at −3 dB a side (×1/√2), live and in the export alike.
        double side = 1 / Math.Sqrt(2);
        Assert.InRange(Peak(0), 0.125 * side * 0.98, 0.125 * side * 1.02);
        Assert.Equal(0, Peak(1));                                               // muted: silent on its meter too
        Assert.InRange(Peak(2), 0.5 * side * 0.98, 0.5 * side * 1.02);
        Assert.InRange(Rms(2), 0.5 * side / Math.Sqrt(2) * 0.97, 0.5 * side / Math.Sqrt(2) * 1.03);   // a sine's RMS = peak / √2
        Assert.InRange(b.MasterPeakL, 0.5 * side, 0.626 * side);                // 0.125 + 0.5 at most
        Assert.True(double.IsFinite(b.MomentaryLufs) && double.IsFinite(meters.Latest!.ShortTermLufs));
        Assert.Same(meters.Latest, meters.At(long.MaxValue));
    }

    [Fact]
    public async Task MultiTrackRecording_WithAMutedTrack_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.MultiTrack);
        var tracks = EditOps.AudioTracksFor(s, null, 3);
        EditOps.PlaceMediaAllStreams(p, s, p.Media[0], 0, null, tracks);
        tracks[1].Muted = true;
        await AssertMixMatchesExport(p, "multitrack_muted");
    }

    [Fact]
    public async Task LoopPastTheEnd_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);                               // 8 s of 220 Hz
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        EditOps.TrimEnd(p, c, Sec(10.5));                                      // loops 2.5 s
        await AssertMixMatchesExport(p, "loop");
    }

    [Fact]
    public async Task KeyframedVolume_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        var v = c.GetOrCreateParam(ParamIds.Volume);
        v.SetKeyframe(Sec(1), 0);
        v.SetKeyframe(Sec(3), -18);
        // Both step the gain every 256 clip samples, at the same points: what's left is float rounding.
        await AssertMixMatchesExport(p, "keyframed_volume", limit: 0.0005);
    }

    [Fact]
    public async Task AutoDuck_FindsTheVoice_AndTheDuckedMixMatchesExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav, fx.Red);                       // music: 8 s sine; "voice": the red clip's tone
        var voiceTrack = s.A1();
        var musicTrack = s.AudioTracks.Skip(1).First();
        var music = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, musicTrack).Single();
        var voice = EditOps.PlaceMedia(p, s, p.Media[1], Sec(2), null, voiceTrack).Single();
        voice.Duration = Sec(2);

        var levels = AutoDuck.VoiceLevels(p, s.Id, [voiceTrack.Id]);
        var regions = AutoDuck.SpeechRegions(levels, new DuckSettings());
        var (a, b) = Assert.Single(regions);
        Assert.InRange(a, Sec(1.98), Sec(2.02));
        Assert.InRange(b, Sec(3.98), Sec(4.02));

        Assert.True(AutoDuck.ApplyToClip(music, AutoDuck.Envelope(regions, new DuckSettings())));
        Assert.Equal(-12, music.Params[ParamIds.Volume].Evaluate(Sec(3)), 6);
        await AssertMixMatchesExport(p, "auto_duck", limit: 0.0005);
    }

    [Theory]
    [InlineData(FadeCurve.Linear)] [InlineData(FadeCurve.Smooth)] [InlineData(FadeCurve.EqualPower)]
    [InlineData(FadeCurve.Fast)] [InlineData(FadeCurve.Slow)] [InlineData(FadeCurve.Sharp)]
    public async Task EveryFadeCurve_MatchesExport(FadeCurve curve)
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        EditOps.SetFadeIn(c, Sec(2));
        EditOps.SetFadeOut(c, Sec(3));
        c.FadeInCurve = curve;
        c.FadeOutCurve = curve == FadeCurve.Fast ? FadeCurve.Slow : curve;            // in and out set separately too
        await AssertMixMatchesExport(p, "fade_" + curve);
    }

    [Fact]
    public async Task Varispeed_IsCloseToExport()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav);
        var c = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        c.PreservePitch = false;
        EditOps.SetSpeed(p, c, 1.5);
        // The exporter resamples twice (to 48 kHz, then asetrate + aresample); the live mix once. Same pitch and
        // speed; tiny filter differences.
        await AssertMixMatchesExport(p, "varispeed", limit: 0.02);
        using var mixer = new TimelineAudioMixer(p, p.ActiveSequenceId);
        Assert.Empty(mixer.NotExact);
    }

    [Fact]
    public async Task PitchPreservingSpeed_AndReverse_AreReported()
    {
        if (!Ready()) return;
        var (p, s) = await ProjectAsync(fx.Wav, fx.Wav);
        var a = EditOps.PlaceMedia(p, s, p.Media[0], 0, null, s.A1()).Single();
        EditOps.SetSpeed(p, a, 1.5);                                           // PreservePitch defaults to true
        var b = EditOps.PlaceMedia(p, s, p.Media[1], Sec(9), null, s.A1()).Single();
        b.Reverse = true;
        using var mixer = new TimelineAudioMixer(p, p.ActiveSequenceId);
        Assert.Equal(2, mixer.NotExact.Count);
    }
}
