using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

[Collection("media")]
public class ExportTests(MediaFixture fx)
{
    private static ExportProfile FastH264() => new()
    {
        Name = "Test", Width = 320, Height = 180, FrameRate = "60", Quality = 23, Preset = "ultrafast", PreferHardware = false,
    };

    private async Task<(Project P, Sequence S)> NewProjectAsync(params string[] files)
    {
        var p = Project.CreateDefault("Export test");
        p.Settings.Width = 320; p.Settings.Height = 180;
        foreach (var f in files) p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools!, f));
        return (p, p.ActiveSequence);
    }

    private async Task<ExportResult> ExportAsync(Project p, ExportProfile prof, string name, long? end = null)
    {
        string outPath = Path.Combine(fx.Dir, "out", name + prof.Extension);
        var job = new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, end ?? p.ActiveSequence.Duration);
        var res = await ExportRunner.RunAsync(fx.Tools!, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error + "\nLog: " + (File.Exists(res.LogPath) ? File.ReadAllText(res.LogPath) : ""));
        return res;
    }

    [Fact]
    public async Task AVSync_SurvivesTrimOffsetAndExport()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Sync);
        var clips = EditOps.PlaceMedia(p, seq, p.Media[0], Sec(1.5), seq.V1(), seq.A1());
        foreach (var c in clips) EditOps.TrimStart(p, c, Sec(2.0));     // drop the first 0.5 s of source
        var res = await ExportAsync(p, FastH264(), "sync");

        // Flash was at source 2.0 s -> timeline 1.5 + (2.0 - 0.0) = 3.5 s.
        var luma = fx.FrameLuma(res.OutputPath!);
        int flashFrame = Array.IndexOf(luma, luma.Max());
        double flashT = flashFrame / 60.0;
        var audio = fx.Audio(res.OutputPath!);
        int onset = Array.FindIndex(audio, s => Math.Abs(s) > 0.05);
        double beepT = onset / 48000.0;
        Assert.InRange(flashT, 3.5 - 1 / 60.0, 3.5 + 1 / 60.0);
        Assert.InRange(beepT, 3.5 - 0.002, 3.5 + 1 / 60.0);
        Assert.InRange(Math.Abs(flashT - beepT), 0, 1 / 60.0 + 0.001);
    }

    [Fact]
    public async Task Crossfade_BlendsBothClips_AndDurationIsExact()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Red, fx.Blue);
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), seq.A1());          // red 0..3
        EditOps.PlaceMedia(p, seq, p.Media[1], Sec(2), seq.V1(), seq.A1());     // blue 2..5, 1 s crossfade
        var res = await ExportAsync(p, FastH264(), "xfade");
        Assert.InRange(res.MeasuredDurationSeconds!.Value, 5 - 0.05, 5 + 0.05);
        Assert.Equal(300, fx.FrameLuma(res.OutputPath!).Length);                // 5 s * 60 fps exactly

        var early = fx.FrameColor(res.OutputPath!, 1.0);
        var mid = fx.FrameColor(res.OutputPath!, 2.5);
        var late = fx.FrameColor(res.OutputPath!, 4.0);
        Assert.True(early.R > 150 && early.B < 60, $"early {early}");
        Assert.True(late.B > 150 && late.R < 60, $"late {late}");
        Assert.True(mid.R > 70 && mid.B > 70, $"mid should be a red/blue blend, got {mid}");
    }

    [Fact]
    public async Task SpeedFadesTitlesStillsAndMusic_RenderToPlayableFile()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Cfr60, fx.Still, fx.Wav, fx.Ntsc, fx.Alpha);
        var v = EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), seq.A1());
        EditOps.SetSpeed(p, v[0], 2.0); EditOps.SetSpeed(p, v[1], 2.0);    // 6 s -> 3 s
        var still = EditOps.PlaceMedia(p, seq, p.Media[1], Sec(3), seq.V1(), null, Sec(2))[0];
        EditOps.SetFadeOut(still, Sec(0.5));
        var ntsc = EditOps.PlaceMedia(p, seq, p.Media[3], Sec(5), seq.V1(), seq.A1());
        ntsc[0].Reverse = true;
        ntsc[0].GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 100);
        ntsc[0].GetOrCreateParam(ParamIds.Scale).SetKeyframe(Sec(2), 150, Interpolation.Smooth);
        ntsc[0].GetOrCreateParam(ParamIds.Saturation).Value = 1.4;
        ntsc[0].GetOrCreateParam(ParamIds.Exposure).Value = 0.3;
        ntsc[0].GetOrCreateParam(ParamIds.PositionX).SetKeyframe(0, -50);
        ntsc[0].GetOrCreateParam(ParamIds.PositionX).SetKeyframe(Sec(3), 50);
        EditOps.PlaceMedia(p, seq, p.Media[4], Sec(1), seq.Tracks[1], null)[0].GetOrCreateParam(ParamIds.Rotation).Value = 15;
        var title = new Clip { Kind = ClipKind.Title, Name = "Title", Start = Sec(0.5), Duration = Sec(3), FadeIn = Sec(0.5), Title = new TitleSettings { Text = "NORTHERN\nFRONTIER", FontSize = 40, OutlineWidth = 2 } };
        title.GetOrCreateParam(ParamIds.Opacity).SetKeyframe(0, 0);
        title.GetOrCreateParam(ParamIds.Opacity).SetKeyframe(Sec(1), 100);
        EditOps.AddClip(seq, seq.Tracks[0], title);
        var music = EditOps.PlaceMedia(p, seq, p.Media[2], 0, null, seq.Tracks.First(t => t.Name == "Music"))[0];
        EditOps.SetFadeIn(music, Sec(1));
        seq.Tracks.First(t => t.Name == "Music").VolumeDb = -6;

        var res = await ExportAsync(p, FastH264(), "everything");
        double expected = Flicks.ToSeconds(seq.Duration);
        Assert.InRange(res.MeasuredDurationSeconds!.Value, expected - 0.06, expected + 0.06);
        var probe = await MediaProbe.ProbeAsync(fx.Tools, res.OutputPath!);
        Assert.Equal("h264", probe.VideoCodec);
        Assert.Equal("aac", probe.AudioCodec);
        Assert.Equal(320, probe.Width);
    }

    [Fact]
    public async Task AudioOnly_WavExport_HasExactSampleCount()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Wav);
        EditOps.PlaceMedia(p, seq, p.Media[0], Sec(0.25), null, seq.A1());
        var res = await ExportAsync(p, ExportPresets.Get("Audio only — WAV"), "audio");
        var samples = fx.Audio(res.OutputPath!);
        Assert.Equal(Flicks.ToSamplesFloor(Sec(8.25), 48000), samples.Length);
        Assert.True(samples.Take(48000 / 4 - 10).All(s => s == 0));           // silence before the clip starts
    }

    [Fact]
    public async Task Range_And_ProRes4444_Alpha()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Alpha);
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), null);
        var prof = ExportPresets.Get("ProRes 4444 + alpha (MOV)");
        prof.Width = 320; prof.Height = 180; prof.AudioCodec = AudioCodec.None;
        string outPath = Path.Combine(fx.Dir, "out", "alpha.mov");
        var job = new ExportJob(p, seq.Id, prof, outPath, Sec(0.5), Sec(1.5));
        var res = await ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        var probe = await MediaProbe.ProbeAsync(fx.Tools, res.OutputPath!);
        Assert.True(probe.HasAlpha);
        Assert.InRange(Flicks.ToSeconds(probe.Duration), 0.95, 1.05);
    }

    [Fact]
    public async Task Export_NeverOverwritesSilently_AndCancelLeavesNoFiles()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Cfr60);
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), seq.A1());
        string dir = Path.Combine(fx.Dir, "out2");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, "exists.mp4");
        File.WriteAllText(target, "precious");
        var job = new ExportJob(p, seq.Id, FastH264(), target, 0, seq.Duration);
        var res = await ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.False(res.Success);
        Assert.Equal("precious", File.ReadAllText(target));

        var slow = FastH264(); slow.Width = 1920; slow.Height = 1080; slow.Preset = "veryslow";
        var job2 = new ExportJob(p, seq.Id, slow, Path.Combine(dir, "cancel.mp4"), 0, seq.Duration);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(700));
        var res2 = await ExportRunner.RunAsync(fx.Tools, job2, null, cts.Token, Path.Combine(fx.Dir, "logs"));
        Assert.True(res2.Cancelled);
        Assert.Equal(["exists.mp4"], Directory.GetFiles(dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task MissingMedia_IsSkippedWithWarning_NotACrash()
    {
        if (fx.Tools == null) return;
        var (p, seq) = await NewProjectAsync(fx.Red);
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), null);
        p.Media[0].IsMissing = true;
        var res = await ExportAsync(p, FastH264(), "missing");
        Assert.Contains(res.Warnings, w => w.Contains("missing"));
    }

    [Fact]
    public async Task Colours_SurviveExport_ForStillsAndTheChannelMixer()
    {
        // Regression: swscale's default fast RGB→YUV path darkened anything passing through RGB by 3–5 levels
        // (a PNG logo, or any clip with exposure/temperature/tint, which run through the RGB-only colorchannelmixer).
        if (fx.Tools == null) return;
        string png = Path.Combine(fx.Dir, "flat_2040c0.png");
        if (!File.Exists(png))
            await fx.Tools.RunFfmpegAsync(["-v", "error", "-y", "-f", "lavfi", "-i", "color=c=0x2040C0:s=320x180", "-frames:v", "1", png], default);
        foreach (var (name, exposure) in new[] { ("still", 0.0), ("still_mixer", 0.0001) })
        {
            var (p, seq) = await NewProjectAsync(png);
            var c = EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), null, Sec(1)).Single();
            if (exposure != 0) c.GetOrCreateParam(ParamIds.Exposure).Value = exposure;          // mixer on, ~identity
            var res = await ExportAsync(p, FastH264(), "colour_" + name);
            var (r, g, b) = fx.FrameColor(res.OutputPath!, 0.5);
            Assert.True(Math.Abs(r - 32) <= 2 && Math.Abs(g - 64) <= 2 && Math.Abs(b - 192) <= 2,
                $"{name}: (32, 64, 192) came out as ({r:0}, {g:0}, {b:0})");
        }
    }
}

[Collection("media")]
public class FrameRendererTests(MediaFixture fx)
{
    [Fact]
    public async Task PreviewFrame_MatchesExportSemantics()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Frame");
        p.Settings.Width = 320; p.Settings.Height = 180;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Red));
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Blue));
        var seq = p.ActiveSequence;
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), null);
        EditOps.PlaceMedia(p, seq, p.Media[1], Sec(2), seq.V1(), null);
        var png = await FrameRenderer.RenderPngAsync(fx.Tools, p, seq, Sec(4), 160, 90, CancellationToken.None);
        Assert.NotNull(png);
        Assert.Equal(0x89, png![0]);           // PNG signature
        string f = Path.Combine(fx.Dir, "frame.png");
        File.WriteAllBytes(f, png);
        var c = fx.FrameColor(f, 0);
        Assert.True(c.B > 150 && c.R < 60, $"expected blue at 4 s, got {c}");
    }
}

[Collection("media")]
public class TitleTests(MediaFixture fx)
{
    [Fact]
    public async Task Title_IsTransparentAroundText_FootageShowsThrough()
    {
        // Regression: titles once rendered as an opaque black full-frame box.
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Title");
        p.Settings.Width = 320; p.Settings.Height = 180;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Red));
        var seq = p.ActiveSequence;
        EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), null);
        var title = new Clip { Kind = ClipKind.Title, Start = 0, Duration = Sec(3), Title = new TitleSettings { Text = "HI", FontSize = 30, VerticalAnchor = 0.5 } };
        title.GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 90);
        title.GetOrCreateParam(ParamIds.Scale).SetKeyframe(Sec(2), 100);
        EditOps.AddClip(seq, seq.Tracks[0], title);
        var png = await FrameRenderer.RenderPngAsync(fx.Tools, p, seq, Sec(1), 320, 180, CancellationToken.None);
        string f = Path.Combine(fx.Dir, "title.png");
        File.WriteAllBytes(f, png!);
        var c = fx.FrameColor(f, 0);   // average over the frame: mostly red footage, a little white text
        Assert.True(c.R > 180 && c.G < 90, $"footage should show through the title, got {c}");
    }
}

public class FilterGraphTests
{
    [Fact]
    public void AnimatedScale_KeepsFrameSizeConstant()
    {
        // FFmpeg >= 7 errors on mid-stream frame-size changes ("Invalid argument"); animated scale must use
        // the fixed-size pad+zoompan path, never a per-frame scale.
        var (p, seq, m) = ProjectWithMedia(10, audio: false);
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        c.GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 100);
        c.GetOrCreateParam(ParamIds.Scale).SetKeyframe(Sec(2), 150);
        var prof = new ExportProfile { Width = 320, Height = 180, AudioCodec = AudioCodec.None, PreferHardware = false };
        var plan = FilterGraphBuilder.Build(p, seq, prof, new EncoderInfo("libx264", VideoCodecFamily.H264, false, "CPU"), 0, seq.Duration, Path.GetTempPath());
        Assert.Contains("zoompan=", plan.FilterGraph);
        Assert.Contains("s=480x270", plan.FilterGraph);          // 320x180 fitted * 1.5 max scale
        Assert.DoesNotContain("eval=frame", plan.FilterGraph.Split("[v0]")[0]);
    }
}

[Collection("media")]
public class LoopExportTests(MediaFixture fx)
{
    [Fact]
    public async Task LoopedClip_ExportsWrappedFrames()
    {
        if (fx.Tools == null) return;
        var p = Project.CreateDefault("Loop");
        p.Settings.Width = 320; p.Settings.Height = 180;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools, fx.Cfr60));       // 6 s testsrc2 (frames all differ)
        var seq = p.ActiveSequence;
        var c = EditOps.PlaceMedia(p, seq, p.Media[0], 0, seq.V1(), seq.A1());
        foreach (var x in c) EditOps.TrimEnd(p, x, Sec(9));
        var prof = new ExportProfile { Name = "T", Width = 320, Height = 180, FrameRate = "60", Preset = "ultrafast", Quality = 18, PreferHardware = false };
        var job = new ExportJob(p, seq.Id, prof, Path.Combine(fx.Dir, "out", "loop.mp4"), 0, seq.Duration);
        var res = await ExportRunner.RunAsync(fx.Tools, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        Assert.InRange(res.MeasuredDurationSeconds!.Value, 8.95, 9.05);
        var luma = fx.FrameLuma(res.OutputPath!);
        Assert.Equal(540, luma.Length);
        // Second 7 of the timeline is second 1 of the media again; second 4 is genuinely different footage.
        double same = Math.Abs(luma[7 * 60] - luma[1 * 60]);
        double diff = Math.Abs(luma[4 * 60] - luma[1 * 60]);
        Assert.True(same < 1.5, $"looped frame should match: |{luma[420]:0.0} - {luma[60]:0.0}|");
        Assert.True(diff > same, $"control frame should differ more ({diff:0.00} vs {same:0.00})");
    }
}
