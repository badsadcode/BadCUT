using System.Globalization;
using System.Text.RegularExpressions;
using NoorCut.Audio;
using NoorCut.Export;
using NoorCut.Media;

namespace NoorCut.Tests;

public class LoudnessMeterTests
{
    private static float[] Sine(double freq, double amplitudeDbfs, double seconds, int channels, int rate = 48000)
    {
        double a = Math.Pow(10, amplitudeDbfs / 20);
        int n = (int)(seconds * rate);
        var buf = new float[n * channels];
        for (int i = 0; i < n; i++)
        {
            float v = (float)(a * Math.Sin(2 * Math.PI * freq * i / rate));
            for (int c = 0; c < channels; c++) buf[i * channels + c] = v;
        }
        return buf;
    }

    [Fact]
    public void EbuTech3341_Case1_StereoSineAtMinus23_ReadsMinus23Lufs()
    {
        var m = new LoudnessMeter(2, 48000);
        m.Process(Sine(1000, -23, 20, 2));
        var r = m.Result;
        Assert.Equal(-23.0, r.IntegratedLufs, 1);
        Assert.Equal(-23.0, r.MaxMomentaryLufs, 1);
        Assert.Equal(-23.0, r.MaxShortTermLufs, 1);
        Assert.Equal(0.0, r.LoudnessRangeLu, 1);
        Assert.Equal(-23.0, r.TruePeakDbtp, 1);
    }

    [Fact]
    public void ChunkingDoesNotChangeTheResult()
    {
        var sig = Sine(440, -12, 6, 2);
        var a = new LoudnessMeter(2, 48000);
        a.Process(sig);
        var b = new LoudnessMeter(2, 48000);
        for (int i = 0; i < sig.Length; i += 2 * 777) b.Process(sig.AsSpan(i, Math.Min(2 * 777, sig.Length - i)));
        Assert.Equal(a.Result.IntegratedLufs, b.Result.IntegratedLufs, 9);
    }

    [Fact]
    public void Silence_IsSilent_AndGatingIgnoresQuietParts()
    {
        var m = new LoudnessMeter(2, 48000);
        m.Process(new float[48000 * 2 * 5]);
        Assert.True(m.Result.IsSilent);

        // 10 s at -23 then 10 s at -80 dBFS: the quiet half falls under the gates, so integrated stays ≈ -23.
        // (Without gating it would be ≈ -26.) The few 400 ms blocks straddling the drop are legitimately
        // partly loud, so allow a hair below -23.
        var g = new LoudnessMeter(2, 48000);
        g.Process(Sine(1000, -23, 10, 2));
        g.Process(Sine(1000, -80, 10, 2));
        Assert.InRange(g.Result.IntegratedLufs, -23.15, -22.95);
    }

    [Fact]
    public void TruePeak_CatchesInterSamplePeaks()
    {
        // A full-scale sine at fs/4 sampled at 45° phase: every sample is ±0.707, but the waveform peaks at 1.0.
        int n = 48000;
        var buf = new float[n];
        for (int i = 0; i < n; i++) buf[i] = (float)Math.Sin(2 * Math.PI * 12000 * i / 48000.0 + Math.PI / 4);
        var m = new LoudnessMeter(1, 48000);
        m.Process(buf);
        Assert.InRange(m.Result.SamplePeakDbfs, -3.1, -2.9);
        Assert.InRange(m.Result.TruePeakDbtp, -0.3, 0.2);
    }

    [Fact]
    public void NormalizationGain_RespectsTruePeakCeiling()
    {
        var quietWithPeaks = new LoudnessResult(-20, 5, -15, -17, -2, -2, 60);
        var (g, limited) = LoudnessAnalysis.NormalizationGain(quietWithPeaks, LoudnessTarget.Common[0]);
        Assert.True(limited);
        Assert.Equal(1.0, g, 2);          // only +1 dB allowed before hitting -1 dBTP
        var (g2, l2) = LoudnessAnalysis.NormalizationGain(new LoudnessResult(-20, 5, -15, -17, -12, -11, 60), LoudnessTarget.Common[0]);
        Assert.False(l2);
        Assert.Equal(6.0, g2, 2);
    }
}

/// <summary>Our meter vs FFmpeg's ebur128 filter on real decoded audio.</summary>
[Collection("media")]
public class LoudnessVsFfmpegTests(MediaFixture fx)
{
    private async Task<string> Gen(string name, string args)
    {
        string path = Path.Combine(fx.Dir, name);
        if (File.Exists(path)) return path;
        var list = new List<string> { "-v", "error", "-y" };
        list.AddRange(Regex.Matches(args, "\"[^\"]*\"|\\S+").Select(m => m.Value.Trim('"')));
        list.Add(path);
        var r = await FfmpegTools.RunAsync(fx.Tools!.FfmpegPath, list, false, default);
        Assert.True(r.ExitCode == 0, r.StdErr);
        return path;
    }

    private async Task<(double I, double Lra, double Tp)> FfmpegEbur128(string path)
    {
        var r = await fx.Tools!.RunFfmpegAsync(["-hide_banner", "-nostats", "-i", path, "-af", "ebur128=peak=true", "-f", "null", "-"]);
        string s = r.StdErr[r.StdErr.LastIndexOf("Summary:", StringComparison.Ordinal)..];
        double Get(string label) => double.Parse(Regex.Match(s, label + @":\s+(-?[\d.]+|-inf)").Groups[1].Value.Replace("-inf", "-999"), CultureInfo.InvariantCulture);
        return (Get("I"), Get("LRA"), Get("Peak"));
    }

    [Theory]
    [InlineData("pink.wav", "-f lavfi -i anoisesrc=c=pink:a=0.3:d=12:r=48000 -ac 2", 2)]
    [InlineData("dynamic.wav", "-f lavfi -i \"aevalsrc=exprs='0.5*sin(2*PI*220*t)*(0.08+0.92*lt(mod(t,8),3))|0.4*sin(2*PI*330*t)*(0.1+0.9*lt(mod(t,8),3))':s=48000:d=24\"", 2)]
    [InlineData("surround51.wav", "-f lavfi -i anoisesrc=c=pink:a=0.2:d=10:r=48000 -af \"pan=5.1|FL=c0|FR=c0|FC=0.7*c0|LFE=c0|BL=0.5*c0|BR=0.5*c0\"", 6)]
    [InlineData("rate441.wav", "-f lavfi -i anoisesrc=c=brown:a=0.4:d=10:r=44100 -ac 2", 2)]
    public async Task MatchesFfmpegEbur128(string name, string genArgs, int channels)
    {
        if (fx.Tools == null) return;
        string path = await Gen(name, genArgs);
        var ours = await LoudnessAnalysis.AnalyzeFileAsync(fx.Tools, path, channels);
        var ff = await FfmpegEbur128(path);
        Assert.InRange(ours.IntegratedLufs, ff.I - 0.2, ff.I + 0.2);
        Assert.InRange(ours.LoudnessRangeLu, ff.Lra - 1.0, ff.Lra + 1.0);
        Assert.InRange(ours.TruePeakDbtp, ff.Tp - 0.5, ff.Tp + 0.5);
    }
}

[Collection("media")]
public class LoudnessExportTests(MediaFixture fx)
{
    [Fact]
    public async Task TimelineAnalysis_And_NormalizedExport_HitTheTarget()
    {
        if (fx.Tools == null) return;
        var p = NoorCut.Core.Model.Project.CreateDefault("Loud");
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Wav));      // 8 s, 220 Hz sine at 1/8 amplitude
        var seq = p.ActiveSequence;
        NoorCut.Timeline.EditOps.PlaceMedia(p, seq, p.Media[0], 0, null, seq.A1());
        var before = await LoudnessAnalysis.AnalyzeTimelineAsync(fx.Tools, p, seq, 0, seq.Duration);
        Assert.InRange(before.IntegratedLufs, -25, -15);

        var prof = ExportPresets.Get("Audio only — WAV");
        prof.NormalizeLufs = -14;
        prof.TruePeakCeiling = -1;
        var job = new ExportJob(p, seq.Id, prof, Path.Combine(fx.Dir, "out", "normalized.wav"), 0, seq.Duration);
        var res = await ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        Assert.Contains(res.Notes, n => n.StartsWith("Loudness:"));
        var after = await LoudnessAnalysis.AnalyzeFileAsync(fx.Tools, res.OutputPath!, 2);
        // A pure sine has a low crest factor, so -14 LUFS fits under the -1 dBTP ceiling.
        Assert.InRange(after.IntegratedLufs, -14.3, -13.7);
        Assert.True(after.TruePeakDbtp <= -0.9, $"true peak {after.TruePeakDbtp}");
    }
}
