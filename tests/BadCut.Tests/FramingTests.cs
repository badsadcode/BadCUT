using BadCut.Core.Model;
using BadCut.Core.Serialization;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>
/// Fit (whole picture, bars) vs Fill (cover the frame, crop) for media whose shape differs from the project,
/// checked on real exported pixels. Position X pans a filled clip.
/// </summary>
[Collection("media")]
public class FramingTests(MediaFixture fx)
{
    private async Task<string> ExportAsync(string file, int w, int h, string name, Action<Project, Clip> setup)
    {
        var p = Project.CreateDefault(name);
        p.Settings.Width = w; p.Settings.Height = h;
        var m = await MediaProbe.ProbeAsync(fx.Tools!, file);
        p.Media.Add(m);
        var seq = p.ActiveSequence;
        var clip = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null).Single();
        setup(p, clip);
        var prof = new ExportProfile { Name = "Framing", Width = w, Height = h, FrameRate = "30", Quality = 18, Preset = "ultrafast", PreferHardware = false };
        string outPath = Path.Combine(fx.Dir, "out", name + prof.Extension);
        var res = await ExportRunner.RunAsync(fx.Tools!, new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, seq.Duration), null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(res.Success, res.Error);
        return outPath;
    }

    private static bool IsBlack((double R, double G, double B) c) => c.R < 30 && c.G < 30 && c.B < 30;
    private static bool IsGreen((double R, double G, double B) c) => c.G > 120 && c.R < 60 && c.B < 60;

    [Fact]
    public async Task VerticalClip_In16x9_Fit_HasSideBars_Fill_CoversTheFrame()
    {
        if (fx.Tools == null) return;
        string fit = await ExportAsync(fx.TallGreen, 320, 180, "tall_fit", (_, _) => { });
        Assert.True(IsBlack(fx.RegionColor(fit, 1, 0.02, 0.1, 0.12, 0.9)));       // left bar
        Assert.True(IsGreen(fx.RegionColor(fit, 1, 0.45, 0.1, 0.55, 0.9)));       // picture in the middle

        string fill = await ExportAsync(fx.TallGreen, 320, 180, "tall_fill", (_, c) => c.Fit = FrameFit.Fill);
        Assert.True(IsGreen(fx.RegionColor(fill, 1, 0.0, 0.0, 0.1, 1.0)));       // edges covered
        Assert.True(IsGreen(fx.RegionColor(fill, 1, 0.9, 0.0, 1.0, 1.0)));
    }

    [Fact]
    public async Task WideClip_InVertical_Fill_CropsAndPositionXPans()
    {
        if (fx.Tools == null) return;
        string fit = await ExportAsync(fx.WideRedBlue, 180, 320, "wide_fit", (_, _) => { });
        Assert.True(IsBlack(fx.RegionColor(fit, 1, 0.1, 0.02, 0.9, 0.15)));       // letterbox top

        // Filled: 320×180 → 569×320, so the vertical window shows the middle; Position X pans it.
        string right = await ExportAsync(fx.WideRedBlue, 180, 320, "wide_fill_panred", (_, c) =>
        {
            c.Fit = FrameFit.Fill;
            c.GetOrCreateParam(ParamIds.PositionX).Value = 150;   // picture moves right → its red left half shows
        });
        var r = fx.RegionColor(right, 1, 0, 0, 1, 1);
        Assert.True(r.R > 150 && r.B < 60, $"expected red, got {r}");

        string left = await ExportAsync(fx.WideRedBlue, 180, 320, "wide_fill_panblue", (_, c) =>
        {
            c.Fit = FrameFit.Fill;
            c.GetOrCreateParam(ParamIds.PositionX).Value = -150;
        });
        var b = fx.RegionColor(left, 1, 0, 0, 1, 1);
        Assert.True(b.B > 150 && b.R < 60, $"expected blue, got {b}");
    }

    [Fact]
    public async Task ProjectDefault_AppliesToClips_AndClipOverrideWins()
    {
        if (fx.Tools == null) return;
        string byDefault = await ExportAsync(fx.TallGreen, 320, 180, "default_fill", (p, _) => p.Settings.DefaultFit = FrameFit.Fill);
        Assert.True(IsGreen(fx.RegionColor(byDefault, 1, 0.0, 0.0, 0.1, 1.0)));

        string overridden = await ExportAsync(fx.TallGreen, 320, 180, "override_fit", (p, c) => { p.Settings.DefaultFit = FrameFit.Fill; c.Fit = FrameFit.Fit; });
        Assert.True(IsBlack(fx.RegionColor(overridden, 1, 0.02, 0.1, 0.12, 0.9)));
    }

    [Fact]
    public async Task Blur_FillsTheBarsWithABlurredCopy_AndPositionMovesOnlyTheSharpPicture()
    {
        if (fx.Tools == null) return;
        // Wide red|blue clip in a vertical frame: Fit leaves black bars above and below; Blur fills them.
        string blur = await ExportAsync(fx.WideRedBlue, 180, 320, "wide_blur", (_, c) => c.Fit = FrameFit.Blur);
        var topLeft = fx.RegionColor(blur, 1, 0.0, 0.02, 0.3, 0.15);
        var topRight = fx.RegionColor(blur, 1, 0.7, 0.02, 1.0, 0.15);
        Assert.False(IsBlack(topLeft), $"top-left should be blurred picture, got {topLeft}");
        Assert.True(topLeft.R > topLeft.B, $"backdrop is the clip (red side), got {topLeft}");   // not just grey mush
        Assert.True(topRight.B > topRight.R, $"backdrop is the clip (blue side), got {topRight}");
        // Darkened: the backdrop is dimmer than the sharp picture in the middle.
        var mid = fx.RegionColor(blur, 1, 0.0, 0.45, 0.4, 0.55);
        Assert.True(mid.R > topLeft.R + 10, $"sharp red {mid} should be brighter than backdrop {topLeft}");
        // The sharp picture is the whole clip (fit): its left edge is red, right edge blue.
        Assert.True(mid.R > 150 && mid.B < 80, $"middle-left should be sharp red, got {mid}");

        // Moving the clip moves the sharp picture only; the backdrop still covers the whole frame.
        string moved = await ExportAsync(fx.WideRedBlue, 180, 320, "wide_blur_moved", (_, c) =>
        {
            c.Fit = FrameFit.Blur;
            c.GetOrCreateParam(ParamIds.PositionY).Value = 120;
        });
        foreach (var (y0, y1) in new[] { (0.0, 0.08), (0.92, 1.0) })
            Assert.False(IsBlack(fx.RegionColor(moved, 1, 0.0, y0, 1.0, y1)), "the backdrop must stay full-frame");
    }

    [Fact]
    public void Blur_AddsABackdropOnlyWhenThereAreBarsToFill()
    {
        var (p, seq, m) = ProjectWithMedia(10, audio: false);   // 1920×1080 media
        var c = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null)[0];
        c.Fit = FrameFit.Blur;
        var enc = new EncoderInfo("libx264", VideoCodecFamily.H264, false, "CPU");
        ExportPlan Plan(int w, int h) => FilterGraphBuilder.Build(p, seq, new ExportProfile { Width = w, Height = h, AudioCodec = AudioCodec.None, PreferHardware = false }, enc, 0, seq.Duration, Path.GetTempPath());

        var same = Plan(320, 180);                 // same 16:9 shape: nothing to fill, no second decode
        Assert.DoesNotContain("gblur", same.FilterGraph);
        var vertical = Plan(180, 320);
        Assert.Contains("gblur", vertical.FilterGraph);
        Assert.Equal(same.InputCount + 1, vertical.InputCount);
    }

    [Fact]
    public void Framing_RoundTripsThroughTheProjectFile()
    {
        var (p, seq, m) = ProjectWithMedia();
        p.Settings.DefaultFit = FrameFit.Fill;
        var clips = EditOps.PlaceMedia(p, seq, m, 0, seq.V1(), null);
        clips[0].Fit = FrameFit.Fit;
        var loaded = ProjectJson.Deserialize(ProjectJson.Serialize(p));
        Assert.Equal(FrameFit.Fill, loaded.Settings.DefaultFit);
        Assert.Equal(FrameFit.Fit, loaded.ActiveSequence.AllClips.Single().Fit);

        // Old projects have neither field: everything fits, as before.
        var old = new Project();
        Assert.Equal(FrameFit.Fit, new Clip().EffectiveFit(old.Settings));
    }
}
