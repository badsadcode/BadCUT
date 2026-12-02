using BadCut.Audio;
using BadCut.Core.Model;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>"Limit peaks to reach the target": planning rules, and real exports measured with our own meter.</summary>
public class NormalizationPlanTests
{
    private static LoudnessResult Mix(double lufs, double truePeak) => new(lufs, 5, lufs + 3, lufs + 2, truePeak, truePeak, 60);
    private static readonly LoudnessTarget Streaming = new("t", -14, -1);

    [Fact]
    public void PeaksAllowIt_NoLimiter()
    {
        var plan = LoudnessAnalysis.PlanNormalization(Mix(-20, -8), Streaming, limitPeaks: true, maxLimitingDb: 6);
        Assert.Equal(6, plan.GainDb);
        Assert.Null(plan.LimiterCeilingDb);
        Assert.False(plan.StoppedShort);
    }

    [Fact]
    public void LimiterOff_StopsShortAtTheCeiling_AsBefore()
    {
        var plan = LoudnessAnalysis.PlanNormalization(Mix(-18.6, -2.2), Streaming, limitPeaks: false, maxLimitingDb: 6);
        Assert.Equal(1.2, plan.GainDb, 2);
        Assert.Null(plan.LimiterCeilingDb);
        Assert.True(plan.StoppedShort);
    }

    [Fact]
    public void LimiterOn_ReachesTheTarget_WithinTheCap()
    {
        // Nerah's Short: needs +4.6 dB, peaks would land at +2.4 dBTP → 3.4 dB of limiting.
        var plan = LoudnessAnalysis.PlanNormalization(Mix(-18.6, -2.2), Streaming, limitPeaks: true, maxLimitingDb: 6);
        Assert.Equal(4.6, plan.GainDb, 2);
        Assert.Equal(-1, plan.LimiterCeilingDb);
        Assert.Equal(3.4, plan.LimitingDb, 2);
        Assert.False(plan.StoppedShort);
    }

    [Fact]
    public void LimiterOn_NeverLimitsMoreThanTheCap()
    {
        // Needs +15 dB with peaks at −2: 14 dB of limiting wanted, 6 allowed → gain = 1 + 6 = 7 dB, stopped short.
        var plan = LoudnessAnalysis.PlanNormalization(Mix(-29, -2), Streaming, limitPeaks: true, maxLimitingDb: 6);
        Assert.Equal(7, plan.GainDb, 2);
        Assert.Equal(6, plan.LimitingDb);
        Assert.True(plan.StoppedShort);
    }

    [Fact]
    public void Defaults_LimitForStreaming_NotForBroadcast()
    {
        Assert.True(LoudnessTarget.Common.Single(t => t.Lufs == -14).LimitByDefault);
        Assert.True(LoudnessTarget.Common.Single(t => t.Lufs == -16).LimitByDefault);
        Assert.False(LoudnessTarget.Common.Single(t => t.Lufs == -23).LimitByDefault);
        Assert.False(LoudnessTarget.Common.Single(t => t.Lufs == -24).LimitByDefault);
    }
}

[Collection("media")]
public class LimiterExportTests(MediaFixture fx)
{
    private async Task<(ExportResult Res, LoudnessResult Measured, float[] Samples)> ExportAsync(string name, bool limit, double maxLimiting = 6)
    {
        var p = Project.CreateDefault(name);
        var m = await MediaProbe.ProbeAsync(fx.Tools!, fx.PeakyWav);
        p.Media.Add(m);
        var seq = p.ActiveSequence;
        EditOps.PlaceMedia(p, seq, m, 0, null, seq.A1());
        var prof = ExportPresets.Get("Audio only — WAV");
        prof.NormalizeLufs = -14; prof.TruePeakCeiling = -1; prof.LimitPeaks = limit; prof.MaxLimitingDb = maxLimiting;
        string outPath = Path.Combine(fx.Dir, "out", name + prof.Extension);
        var res = await ExportRunner.RunAsync(fx.Tools!, new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, seq.Duration), null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        var measured = await LoudnessAnalysis.AnalyzeFileAsync(fx.Tools!, outPath, 2);
        return (res, measured, fx.Audio(outPath));
    }

    [Fact]
    public async Task Limited_ReachesMinus14_WithTruePeakUnderTheCeiling_AndStaysInSync()
    {
        if (fx.Tools == null) return;
        var (res, measured, samples) = await ExportAsync("peaky_limited", limit: true);
        string report = string.Join(" | ", res.Notes);
        Assert.InRange(measured.IntegratedLufs, -14.5, -13.5);
        Assert.True(measured.TruePeakDbtp <= -0.9, $"true peak {measured.TruePeakDbtp:0.00} dBTP over the ceiling. {report}");
        Assert.Contains("peaks limited by up to", report);
        Assert.DoesNotContain("Stopped short", report);

        // Exact length, and the limiter's lookahead is compensated: the first click lands where it does in the source.
        Assert.Equal(6 * 48000, samples.Length);
        var source = fx.Audio(fx.PeakyWav);
        int clickSrc = Array.FindIndex(source, s => Math.Abs(s) > 0.4);
        int clickOut = Array.FindIndex(samples, s => Math.Abs(s) > 0.4);
        Assert.InRange(clickOut - clickSrc, -48, 48);      // within 1 ms
    }

    [Fact]
    public async Task NotLimited_StopsShort_AndSaysHowToReachIt()
    {
        if (fx.Tools == null) return;
        var (res, measured, _) = await ExportAsync("peaky_unlimited", limit: false);
        Assert.True(measured.IntegratedLufs < -16, $"{measured.IntegratedLufs}");
        Assert.True(measured.TruePeakDbtp <= -0.9);
        Assert.Contains("Limit peaks", string.Join(" ", res.Notes));
    }

    [Fact]
    public async Task OverTheCap_LimitsOnlyThatMuch_AndStopsShort()
    {
        if (fx.Tools == null) return;
        var (res, measured, _) = await ExportAsync("peaky_capped", limit: true, maxLimiting: 1);
        Assert.InRange(measured.IntegratedLufs, -17, -15);              // +1 dB more than unlimited, not the full way
        Assert.True(measured.TruePeakDbtp <= -0.9);
        Assert.Contains("more than 1 dB of peak limiting", string.Join(" ", res.Notes));
    }
}
