using BadCut.Core.Model;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>The render window's numbers: parsing FFmpeg's -progress blocks, time left, and a real export reporting them.</summary>
[Collection("media")]
public class RenderStatsTests(MediaFixture fx)
{
    private static Dictionary<string, string> Block(long frame, double outSeconds, long size = 0, string speed = "2.5x", string bitrate = "1500.0kbits/s") => new()
    {
        ["frame"] = frame.ToString(), ["fps"] = "0.00", ["bitrate"] = bitrate, ["total_size"] = size.ToString(),
        ["out_time_us"] = ((long)(outSeconds * 1e6)).ToString(), ["dup_frames"] = "1", ["drop_frames"] = "0",
        ["speed"] = speed, ["progress"] = "continue",
    };

    [Fact]
    public void ParsesFfmpegBlocks()
    {
        var t = new RenderStatsTracker(totalSeconds: 10, fps: 60);
        var s = t.Update(TimeSpan.FromSeconds(2), Block(300, 5, size: 1_000_000));
        Assert.Equal(0.5, s.Fraction, 6);
        Assert.Equal(300, s.Frame);
        Assert.Equal(600, s.TotalFrames);
        Assert.Equal(150, s.AverageFps, 6);
        Assert.Equal(2.5, s.Speed, 6);
        Assert.Equal(1500, s.BitrateKbps, 6);
        Assert.Equal(1, s.DuplicatedFrames);
        Assert.Equal(2_000_000, s.ProjectedSizeBytes);
    }

    [Fact]
    public void FfmpegNoise_IsNotAnError()
    {
        var t = new RenderStatsTracker(10, 30);
        var s = t.Update(TimeSpan.FromSeconds(1), new Dictionary<string, string> { ["bitrate"] = "N/A", ["speed"] = "N/A", ["total_size"] = "N/A", ["out_time_us"] = "N/A", ["progress"] = "continue" });
        Assert.Equal(0, s.Fraction);
        Assert.Null(s.Remaining);
        Assert.Null(s.ProjectedSizeBytes);
    }

    [Fact]
    public void TimeLeft_SteadyRender_IsExact()
    {
        var t = new RenderStatsTracker(100, 30);                       // renders 10 s of video per second
        RenderStats s = null!;
        for (int i = 1; i <= 5; i++) s = t.Update(TimeSpan.FromSeconds(i), Block(i * 300, i * 10));
        Assert.Equal(5, s.Remaining!.Value.TotalSeconds, 3);
        Assert.Equal(300, s.CurrentFps, 3);
    }

    [Fact]
    public void TimeLeft_FollowsASlowdown_FasterThanTheAverageAlone()
    {
        var t = new RenderStatsTracker(100, 30);
        RenderStats s = null!;
        double done = 0;
        for (int i = 1; i <= 20; i++)
        {
            done += i <= 10 ? 4 : 1;                                     // a heavy part of the timeline: 4× slower
            s = t.Update(TimeSpan.FromSeconds(i), Block((long)(done * 30), done));
        }
        double overallOnly = 20.0 * (1 - 0.5) / 0.5;                    // 20 s; the truth at 1 %/s is 50 s
        Assert.InRange(s.Remaining!.Value.TotalSeconds, overallOnly + 10, 50);
    }

    [Fact]
    public void End_IsComplete()
    {
        var t = new RenderStatsTracker(10, 30);
        var b = Block(300, 9.99);
        b["progress"] = "end";
        var s = t.Update(TimeSpan.FromSeconds(3), b);
        Assert.Equal(1, s.Fraction);
        Assert.Equal(TimeSpan.Zero, s.Remaining);
    }

    [Fact]
    public async Task ARealExport_ReportsTheNumbers()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Stats test");
        p.Settings.Width = 320; p.Settings.Height = 180;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60));
        EditOps.PlaceMedia(p, p.ActiveSequence, p.Media[0], 0, p.ActiveSequence.V1(), p.ActiveSequence.A1());
        var prof = ExportPresets.Get("YouTube 1080p");
        prof.Width = 320; prof.Height = 180; prof.FrameRate = "30";
        string outPath = Path.Combine(fx.Dir, "out", "stats.mp4");
        var reports = new List<ExportProgress>();
        var job = new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, p.ActiveSequence.Duration) { AllowOverwrite = true };
        var res = await ExportRunner.RunAsync(fx.Tools, job, new SyncProgress<ExportProgress>(reports.Add), CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);

        var withStats = reports.Where(r => r.Stats != null).ToList();
        Assert.NotEmpty(withStats);
        var last = withStats[^1].Stats!;
        Assert.Equal(1, last.Fraction, 3);
        Assert.Equal(last.TotalFrames, (long)Math.Round(Core.Time.Flicks.ToSeconds(p.ActiveSequence.Duration) * 30));
        Assert.InRange(last.Frame, last.TotalFrames - 2, last.TotalFrames + 2);
        Assert.True(last.SizeBytes > 0);
        Assert.False(string.IsNullOrEmpty(withStats[^1].Encoder));
    }

    /// <summary>Progress&lt;T&gt; posts to the thread pool; this one reports inline so the test sees every report.</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) { lock (this) report(value); }
    }
}
