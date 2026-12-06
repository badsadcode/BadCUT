using System.Globalization;
using System.Numerics;
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Decode;
using BadCut.Export;
using BadCut.Gpu;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>The geometry rules, without a GPU.</summary>
public class PlacementTests
{
    [Fact]
    public void FitFillSizes_MatchTheExporter()
    {
        var tall = new MediaAsset { Width = 1080, Height = 1920, HasVideo = true };
        Assert.Equal((100.0, 178.0), Placement.Fitted(tall, ClipKind.Media, FrameFit.Fit, 320, 178));     // 101.25 → even floor 100
        Assert.Equal((320.0, 570.0), Placement.Fitted(tall, ClipKind.Media, FrameFit.Fill, 320, 178));    // 568.9 → even ceil 570
        Assert.Equal((320.0, 180.0), Placement.Fitted(null, ClipKind.SolidColor, FrameFit.Fit, 320, 180));
    }

    [Fact]
    public void Overlay_TruncatesToEvenPixels_LikeFfmpeg()
    {
        // 101 px wide clip in 320: (320 − 101)/2 = 109.5 → 109 → 108 (even).
        var q = Placement.Corners(320, 180, (101, 180), 1, false, 0, 0, 0, 1);
        Assert.Equal(108f, q.TopLeft.X);
        Assert.Equal(-2, Placement.TruncEven(-1.5));                          // (int)−1.5 = −1 → & ~1 = −2
    }

    [Fact]
    public void Rotation_IsClockwise_AboutTheCentre()
    {
        var q = Placement.Corners(200, 200, (100, 50), 1, false, 90, 0, 0, 1);
        // The top-left corner of a 90° clockwise-rotated clip ends up top-RIGHT of the centre.
        var centre = (q.TopLeft + q.BottomRight) / 2;
        Assert.True(q.TopLeft.X > centre.X && q.TopLeft.Y < centre.Y, $"{q.TopLeft} vs centre {centre}");
    }

    [Fact]
    public void RotationMetadata_MapsDisplayCornersToSourceCorners()
    {
        // Stored frame rotated 90° clockwise for display: display top-left shows the stored bottom-left.
        Assert.Equal(new Vector2(0, 1), Placement.DisplayToSourceUv(new(0, 0), 90));
        Assert.Equal(new Vector2(0, 0), Placement.DisplayToSourceUv(new(1, 0), 90));
        Assert.Equal(new Vector2(1, 1), Placement.DisplayToSourceUv(new(0, 0), 180));
        Assert.Equal(new Vector2(1, 0), Placement.DisplayToSourceUv(new(0, 0), 270));
    }
}

/// <summary>
/// Milestone 2 step 3: the GPU compositor must draw what the EXPORTER draws. Each case renders the same project at the
/// same time through FrameRenderer (FFmpeg, export semantics) and through the D3D11 compositor, and compares pixels.
/// FFmpeg composites in 4:2:0 YUV (half-resolution colour) and scales with bicubic; the GPU in full RGB with bilinear.
/// The exporter's per-frame YUV→YUV scale also uses swscale's fast path (≈1 level off, chosen for export speed).
/// So: raw mean difference, mean difference after a 4×4 box (hides colour-edge subsampling), and the share of boxes
/// that are far off. Measured (RTX 3080 and WARP alike): 0.15–1.6 levels; the limits leave a little headroom.
/// </summary>
[Collection("media")]
public class GpuCompositorTests(MediaFixture fx) : IDisposable
{
    private static GpuDevice? _gpu;
    private static Compositor? _compositor;
    private static readonly object Gate = new();
    private readonly Dictionary<string, VideoDecoder> _decoders = [];
    private TitleImageCache? _titles;
    private byte[]? TitleAt(TitleSettings t, int w, int h, int visible) => (_titles ??= new TitleImageCache(fx.Tools!, Path.Combine(fx.Dir, "titles"))).Get(t, w, h, visible);

    private bool Ready()
    {
        if (fx.Tools == null || !NativeFfmpeg.TryInitialize()) return false;
        lock (Gate)
        {
            if (_gpu == null) { _gpu = GpuDevice.TryCreate(out _); if (_gpu != null) _compositor = new Compositor(_gpu); }
        }
        return _compositor != null;
    }

    private DecodedFrame FrameAt(MediaAsset m, long t)
    {
        if (!_decoders.TryGetValue(m.Path, out var d)) _decoders[m.Path] = d = VideoDecoder.Open(m.Path);
        return d.GetFrameAt(t);
    }

    private async Task<(Project P, Sequence S, List<MediaAsset> M)> ProjectAsync(int w, int h, params string[] files)
    {
        var p = Project.CreateDefault("GPU test");
        p.Settings.Width = w; p.Settings.Height = h;
        var media = new List<MediaAsset>();
        foreach (var f in files) { var m = await MediaProbe.ProbeAsync(fx.Tools!, f); p.Media.Add(m); media.Add(m); }
        return (p, p.ActiveSequence, media);
    }

    private byte[] DecodePng(byte[] png, int w, int h)
    {
        string path = Path.Combine(fx.Dir, "ref_" + Guid.NewGuid().ToString("N")[..8] + ".png");
        File.WriteAllBytes(path, png);
        var r = fx.Tools!.RunFfmpegAsync(["-v", "error", "-i", path, "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1"], default, binaryStdout: true).GetAwaiter().GetResult();
        File.Delete(path);
        Assert.Equal(w * h * 4, r.StdOutBytes!.Length);
        return r.StdOutBytes;
    }

    /// <summary>
    /// Renders t both ways. Returns, in 8-bit levels: raw mean difference, mean difference of 4×4 box averages, and the
    /// share of 4×4 boxes off by more than 12 levels (thin saturated detail where the exporter's 4:2:0 chroma differs).
    /// </summary>
    private async Task<(double Raw, double Boxed, double FarOff, CompositeFrame Gpu)> CompareAsync(Project p, Sequence s, double seconds, string name)
    {
        int w = p.Settings.Width, h = p.Settings.Height;
        long t = FrameRates.SnapToFrame(Flicks.FromSeconds(seconds), p.Settings.FrameRate);
        var png = await FrameRenderer.RenderPngAsync(fx.Tools!, p, s, t, w, h, default);
        Assert.NotNull(png);
        var reference = DecodePng(png!, w, h);
        var gpu = _compositor!.Render(p, s, t, w, h, FrameAt, TitleAt);
        Assert.Empty(gpu.NotOnGpu);

        double raw = 0;
        for (int i = 0; i < reference.Length; i++) if (i % 4 != 3) raw += Math.Abs(reference[i] - gpu.Bgra[i]);
        raw /= reference.Length / 4 * 3;
        double boxed = 0; int boxes = 0, farOff = 0;
        for (int by = 0; by + 4 <= h; by += 4)
            for (int bx = 0; bx + 4 <= w; bx += 4)
                for (int ch = 0; ch < 3; ch++)
                {
                    double a = 0, b = 0;
                    for (int y = by; y < by + 4; y++)
                        for (int x = bx; x < bx + 4; x++) { int i = (y * w + x) * 4 + ch; a += reference[i]; b += gpu.Bgra[i]; }
                    double d = Math.Abs(a - b) / 16;
                    boxed += d; boxes++;
                    if (d > 12) farOff++;
                }
        boxed /= boxes;
        // Keep both images for eyeballing failures (BADCUT_KEEP_GPU_IMAGES=dir copies them somewhere that survives the run).
        string keep = Environment.GetEnvironmentVariable("BADCUT_KEEP_GPU_IMAGES") ?? fx.Dir;
        Directory.CreateDirectory(keep);
        File.WriteAllBytes(Path.Combine(keep, $"gpu_{name}_export.png"), png!);
        string raw32 = Path.Combine(keep, $"gpu_{name}.bgra");
        File.WriteAllBytes(raw32, gpu.Bgra);
        await fx.Tools!.RunFfmpegAsync(["-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{w}x{h}", "-i", raw32, Path.Combine(keep, $"gpu_{name}_gpu.png")], default);
        File.Delete(raw32);
        return (raw, boxed, farOff / (double)boxes, gpu);
    }

    private static void AssertClose((double Raw, double Boxed, double FarOff, CompositeFrame _) r, string what, double boxedLimit = 2.0, double rawLimit = 2.5, double farOffLimit = 0.02)
    {
        string numbers = $"raw mean {r.Raw.ToString("0.00", CultureInfo.InvariantCulture)}, 4×4 mean {r.Boxed.ToString("0.00", CultureInfo.InvariantCulture)}, " +
                         $"{(r.FarOff * 100).ToString("0.00", CultureInfo.InvariantCulture)} % of 4×4 boxes off by > 12 levels";
        Console.WriteLine($"[GPU vs export] {what}: {numbers}");
        Assert.True(r.Boxed < boxedLimit && r.Raw < rawLimit && r.FarOff < farOffLimit, $"{what}: GPU differs from export — {numbers}");
    }

    [Fact]
    public async Task SameSizeVideo_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(1280, 720, fx.Cfr60);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        AssertClose(await CompareAsync(p, s, 1.5, "same"), "1:1 video");
    }

    [Fact]
    public async Task Fit_Fill_Blur_MatchExport()
    {
        if (!Ready()) return;
        foreach (var fit in new[] { FrameFit.Fit, FrameFit.Fill, FrameFit.Blur })
        {
            var (p, s, m) = await ProjectAsync(180, 320, fx.WideRedBlue);
            var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
            c.Fit = fit;
            if (fit == FrameFit.Fill) c.GetOrCreateParam(ParamIds.PositionX).Value = 60;
            // Fill/Blur scale the hard red|blue edge up (bicubic vs bilinear), and Blur adds a 1 px seam where the sharp
            // picture meets the backdrop.
            AssertClose(await CompareAsync(p, s, 1.0, "fit_" + fit), fit.ToString(), farOffLimit: fit == FrameFit.Fit ? 0.02 : 0.04);
        }
    }

    [Fact]
    public async Task PositionScaleRotation_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.GetOrCreateParam(ParamIds.Scale).Value = 50;
        c.GetOrCreateParam(ParamIds.PositionX).Value = 100;
        c.GetOrCreateParam(ParamIds.PositionY).Value = -40;
        c.GetOrCreateParam(ParamIds.Rotation).Value = 30;
        // Downscaling a busy test pattern: FFmpeg's bicubic vs the GPU's bilinear differ on fine detail and rotated edges.
        AssertClose(await CompareAsync(p, s, 2.0, "transform"), "scale + position + rotation", boxedLimit: 2.0, rawLimit: 3.0, farOffLimit: 0.05);
    }

    [Fact]
    public async Task StretchRotation_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.GetOrCreateParam(ParamIds.StretchX).Value = 55;
        c.GetOrCreateParam(ParamIds.StretchY).Value = 130;
        c.GetOrCreateParam(ParamIds.Scale).Value = 70;
        c.GetOrCreateParam(ParamIds.PositionX).Value = -60;
        c.GetOrCreateParam(ParamIds.Rotation).Value = -20;
        AssertClose(await CompareAsync(p, s, 2.0, "stretch"), "stretch + scale + rotation", boxedLimit: 2.0, rawLimit: 3.0, farOffLimit: 0.05);
    }

    [Fact]
    public async Task StretchWithAnimatedScale_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        var top = EditOps.AddTrack(s, TrackKind.Video);
        var t = AddTitle(s, top, new TitleSettings { Text = "WIDE", FontSize = 120 }, startSec: 0, durSec: 4);
        t.GetOrCreateParam(ParamIds.StretchX).Value = 160;
        t.GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 60, Interpolation.Linear);
        t.GetOrCreateParam(ParamIds.Scale).SetKeyframe(Sec(4), 110, Interpolation.Linear);
        foreach (var at in new[] { 0.5, 2.5 })
            // The export resamples twice here (stretch scale, then zoompan) where the GPU samples once: a little softer,
            // not misplaced (unstretched, the same zoom scores raw 3.4 / boxed 1.8; a shifted picture scores far worse).
            AssertClose(await CompareAsync(p, s, at, $"stretch_zoom_{at}"), $"stretched title zooming at {at} s", boxedLimit: 2.4, rawLimit: 4.2);
    }

    private static void Crop(Clip c, double l, double t, double r, double b)
    {
        c.GetOrCreateParam(ParamIds.CropLeft).Value = l; c.GetOrCreateParam(ParamIds.CropTop).Value = t;
        c.GetOrCreateParam(ParamIds.CropRight).Value = r; c.GetOrCreateParam(ParamIds.CropBottom).Value = b;
    }

    [Fact]
    public async Task StillCrop_Fit_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        Crop(c, 30, 10, 5, 25);                                          // an odd shape: bars appear (Fit)
        // Upscaling a cropped test pattern: FFmpeg bicubic vs GPU bilinear differ on sharp detail.
        AssertClose(await CompareAsync(p, s, 1.0, "crop_fit"), "still crop, fitted", boxedLimit: 2.0, rawLimit: 3.0, farOffLimit: 0.05);
    }

    [Fact]
    public async Task StillCrop_Blur_UsesTheCroppedPartForTheBackdropToo()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.Fit = FrameFit.Blur;
        Crop(c, 35, 0, 35, 0);                                           // a tall strip: blurred sides
        AssertClose(await CompareAsync(p, s, 1.0, "crop_blur"), "still crop, blur backdrop", boxedLimit: 2.0, rawLimit: 3.0, farOffLimit: 0.05);
    }

    [Fact]
    public async Task AnimatedCrop_KenBurns_MatchesExportMidMove()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        // Frame-shaped crop zooming from the whole picture into the top-left part: a Ken Burns move.
        foreach (var (id, end) in new[] { (ParamIds.CropLeft, 10.0), (ParamIds.CropTop, 5.0), (ParamIds.CropRight, 40.0), (ParamIds.CropBottom, 45.0) })
        {
            var v = c.GetOrCreateParam(id);
            v.SetKeyframe(0, 0);
            v.SetKeyframe(Sec(4), end);
        }
        Assert.False(Cropping.ChangesShape(c, m[0]));
        // Export: perspective (cubic) then a scale; GPU: one bilinear sample. Same place, slightly different softness.
        AssertClose(await CompareAsync(p, s, 2.0, "crop_animated"), "animated crop halfway", boxedLimit: 2.5, rawLimit: 4.0, farOffLimit: 0.06);
    }

    [Fact]
    public async Task AnimatedExposureTemperatureTint_MatchExportMidAnimation()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        foreach (var (id, a, b) in new[] { (ParamIds.Exposure, -0.5, 0.6), (ParamIds.Temperature, -40.0, 30.0), (ParamIds.Tint, 20.0, -25.0) })
        {
            var v = c.GetOrCreateParam(id);
            v.SetKeyframe(Sec(0.5), a);
            v.SetKeyframe(Sec(3.5), b);
        }
        // Formerly exported as constants; now sendcmd feeds colorchannelmixer the keyframed values frame by frame.
        // Limits: the SAME values as a still grade measure identically here (checked: 3.2 raw at 1.7 s; 2.74 raw and
        // 2.23 % far-off at 3.0 s, to the decimal): the RGB round trip on this busy pattern, not the animation.
        AssertClose(await CompareAsync(p, s, 1.7, "grade_animated"), "animated exposure + temperature + tint", rawLimit: 3.5);
        AssertClose(await CompareAsync(p, s, 3.0, "grade_animated_late"), "animated exposure + temperature + tint, later", rawLimit: 3.5, farOffLimit: 0.03);
    }

    [Fact]
    public async Task BlurEffect_MatchesExport_StillAndAnimated()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var blur = Effects.Add(c, Effects.Blur);
        c.Params[blur.ParamId("amount")].Value = 12;
        AssertClose(await CompareAsync(p, s, 1.0, "fx_blur"), "blur 12 px");
        var a = c.Params[blur.ParamId("amount")];
        a.SetKeyframe(0, 0);
        a.SetKeyframe(Sec(4), 30);
        AssertClose(await CompareAsync(p, s, 2.0, "fx_blur_animated"), "blur animated, 15 px at 2 s");
        blur.Enabled = false;
        // Off = no effect pass at all: a plain 1280×720 → 640×360 downscale of the busy test pattern (the scale test's 3.0).
        AssertClose(await CompareAsync(p, s, 2.0, "fx_blur_off"), "blur switched off", rawLimit: 3.0);
    }

    [Fact]
    public async Task SharpenEffect_MatchesExport_StillAndAnimated()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var sh = Effects.Add(c, Effects.Sharpen);
        c.Params[sh.ParamId("amount")].Value = 1.5;
        // Sharpening amplifies the downscale's pixel differences (×(1 + amount)); the colour bias stays the baseline's
        // (measured +0.4/+1.0/−0.4 vs +0.6/+0.9/+0.3 with no effect), so only the per-pixel limit is wider.
        AssertClose(await CompareAsync(p, s, 1.0, "fx_sharpen"), "sharpen 1.5", rawLimit: 4.2, farOffLimit: 0.03);
        var a = c.Params[sh.ParamId("amount")];
        a.SetKeyframe(0, 0.2);
        a.SetKeyframe(Sec(4), 2.2);
        AssertClose(await CompareAsync(p, s, 2.0, "fx_sharpen_animated"), "sharpen animated (1.2 at 2 s)", rawLimit: 4.2, farOffLimit: 0.03);
    }

    [Fact]
    public async Task VignetteEffect_MatchesExport_StillAndAnimated()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var v = Effects.Add(c, Effects.Vignette);
        c.Params[v.ParamId("amount")].Value = 0.8;
        // Per pixel ≈ the plain downscale's 2.65 (same colour bias); darkening adds a little rounding.
        AssertClose(await CompareAsync(p, s, 1.0, "fx_vignette"), "vignette 0.8", rawLimit: 3.3);
        var a = c.Params[v.ParamId("amount")];
        a.SetKeyframe(0, 0);
        a.SetKeyframe(Sec(4), 1);
        AssertClose(await CompareAsync(p, s, 3.0, "fx_vignette_animated"), "vignette animated (0.75 at 3 s)", rawLimit: 3.3);
    }

    [Fact]
    public async Task ShakeEffect_MovesThePictureLikeTheExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.GetOrCreateParam(ParamIds.Scale).Value = 80;                   // smaller, so the moving edges show in the frame
        var sh = Effects.Add(c, Effects.Shake);
        c.Params[sh.ParamId("amount")].Value = 60;
        foreach (var t in new[] { 0.5, 1.3, 2.7 })
            AssertClose(await CompareAsync(p, s, t, $"fx_shake_{t}"), $"shake at {t} s", rawLimit: 3.0, farOffLimit: 0.05);
        var (dx, _) = Effects.ShakeOffset(c, sh, Sec(1.3));
        Assert.True(Math.Abs(dx) > 1, "the test should catch a real offset");
    }

    [Fact]
    public async Task TwoEffectsInOrder_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var b = Effects.Add(c, Effects.Blur);
        c.Params[b.ParamId("amount")].Value = 4;
        var v = Effects.Add(c, Effects.Vignette);
        c.Params[v.ParamId("amount")].Value = 0.7;
        AssertClose(await CompareAsync(p, s, 1.0, "fx_chain"), "blur then vignette");
    }

    /// <summary>A 17³ "film look" .cube: lifted, warm, softened blues (nonlinear, so interpolation matters).</summary>
    private string WriteTestLut()
    {
        string path = Path.Combine(fx.Dir, "film_look.cube");
        if (File.Exists(path)) return path;
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("TITLE \"Test look\"").AppendLine("LUT_3D_SIZE 17");
        for (int b = 0; b < 17; b++)
            for (int g = 0; g < 17; g++)
                for (int r = 0; r < 17; r++)
                {
                    double R = r / 16.0, G = g / 16.0, B = b / 16.0;
                    sb.AppendLine(string.Create(System.Globalization.CultureInfo.InvariantCulture,
                        $"{Math.Pow(R, 0.8) * 0.95 + 0.04:0.000000} {G * 0.9 + 0.05:0.000000} {Math.Sqrt(B) * 0.85:0.000000}"));
                }
        File.WriteAllText(path, sb.ToString());
        return path;
    }

    [Fact]
    public async Task LutEffect_MatchesExport_FullAndAnimatedStrength()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var l = Effects.Add(c, Effects.Lut);
        l.File = WriteTestLut();
        AssertClose(await CompareAsync(p, s, 1.0, "fx_lut"), "LUT at full strength", rawLimit: 3.3);
        var st = c.Params[l.ParamId("strength")];
        st.SetKeyframe(0, 0);
        st.SetKeyframe(Sec(4), 1);
        AssertClose(await CompareAsync(p, s, 2.0, "fx_lut_half"), "LUT animated (50 % at 2 s)", rawLimit: 3.3);
    }

    [Fact]
    public async Task GlowEffect_MatchesExport_StillAndAnimated()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var g = Effects.Add(c, Effects.Glow);
        AssertClose(await CompareAsync(p, s, 1.0, "fx_glow"), "glow", rawLimit: 3.3);
        var a = c.Params[g.ParamId("amount")];
        a.SetKeyframe(0, 0);
        a.SetKeyframe(Sec(4), 1);
        c.Params[g.ParamId("radius")].SetKeyframe(0, 5);
        c.Params[g.ParamId("radius")].SetKeyframe(Sec(4), 40);
        AssertClose(await CompareAsync(p, s, 3.0, "fx_glow_animated"), "glow animated", rawLimit: 3.3);
    }

    [Theory]
    [InlineData(FadeCurve.Smooth)] [InlineData(FadeCurve.Fast)] [InlineData(FadeCurve.Sharp)]
    public async Task VideoFadeCurves_MatchExport_AwayFromTheMidpoint(FadeCurve curve)
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        EditOps.SetFadeIn(c, Sec(2));
        c.FadeInCurve = curve;
        // 25 % into the fade, where the curves differ most from a straight line (and the old linear export was wrong).
        AssertClose(await CompareAsync(p, s, 0.5, "fade_" + curve), $"{curve} fade-in at 25 %", rawLimit: 3.0);
    }

    [Fact]
    public async Task TypewriterTitle_ShowsTheSameLettersAsTheExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        var title = new Clip { Kind = ClipKind.Title, Name = "t", Duration = Sec(4), Title = new TitleSettings { Text = "Welcome to BadCUT", FontSize = 90 } };
        EditOps.AddClip(s, s.Tracks.First(t => t.Kind == TrackKind.Video && t != s.V1()), title);
        TitleAnimations.Apply(title, p.Settings, TitleIn.Typewriter, TitleOut.None, 2, 0.5);
        foreach (var t in new[] { 0.55, 1.2 })
        {
            int shown = TitleAnimations.VisibleAt(title, Sec(t));
            Assert.InRange(shown, 1, TitleAnimations.TextElements(title.Title!.Text) - 1);   // mid-typing
            AssertClose(await CompareAsync(p, s, t, $"typewriter_{t}"), $"typewriter at {t} s ({shown} letters)", rawLimit: 3.5);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColourWheels_MatchExport(bool withMixer)
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        void Set(string id, double v) => c.GetOrCreateParam(id).Value = v;
        // "Teal and orange": teal shadows, warm highlights, midtones up a touch.
        Set(ColorWheels.X(ColorWheels.Wheel.Lift), -0.5); Set(ColorWheels.Y(ColorWheels.Wheel.Lift), -0.2);
        Set(ColorWheels.X(ColorWheels.Wheel.Gain), 0.45); Set(ColorWheels.Y(ColorWheels.Wheel.Gain), 0.25);
        Set(ColorWheels.Master(ColorWheels.Wheel.Gamma), 0.3);
        Set(ColorWheels.Master(ColorWheels.Wheel.Lift), -0.2);
        if (withMixer) { Set(ParamIds.Exposure, 0.3); Set(ParamIds.Temperature, -20); }
        Assert.False(ColorWheels.Of(c).IsNeutral);
        // An 8-bit RGB round trip on a busy test pattern, like the LUT and sharpen tests: same limits. The boxed mean
        // (1.3–1.4) equals the plain grading controls', so there is no drift in colour or brightness, only rounding.
        AssertClose(await CompareAsync(p, s, 1.5, $"wheels_{withMixer}"), withMixer ? "colour wheels + exposure/temperature" : "colour wheels", rawLimit: 3.3, farOffLimit: 0.03);
    }

    [Fact]
    public async Task TrackEffects_ApplyToEveryClip_LikeTheExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var first = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var second = EditOps.PlaceMedia(p, s, m[0], first.End, s.V1(), null).Single();
        var host = TrackEffects.Host(s.V1());
        var vignette = Effects.Add(host, Effects.Vignette);
        host.Params[vignette.ParamId("amount")].Value = 0.7;
        var blur = Effects.Add(host, Effects.Blur);
        // Keyframed in TIMELINE time: 0 px at the second clip's start, 12 px a second later.
        host.GetOrCreateParam(blur.ParamId("amount")).SetKeyframe(second.Start, 0, Interpolation.Linear);
        host.GetOrCreateParam(blur.ParamId("amount")).SetKeyframe(second.Start + Sec(1), 12, Interpolation.Linear);
        double at = Flicks.ToSeconds(second.Start) + 0.5;                     // halfway up the ramp: 6 px
        Assert.Equal(6, Effects.Value(TrackEffects.Apply(s.V1(), second), TrackEffects.Apply(s.V1(), second).Effects[^1], "amount", Sec(at)), 6);
        AssertClose(await CompareAsync(p, s, at, "track_fx_second"), "track vignette + keyframed blur, second clip", rawLimit: 3.3);
        AssertClose(await CompareAsync(p, s, 1.0, "track_fx_first"), "track effects, first clip", rawLimit: 3.3);
    }

    [Fact]
    public async Task MaskThePicture_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var e = Masks.Add(c, MaskShapeKind.Ellipse);
        c.GetOrCreateParam(e.ParamId("w")).Value = 0.6;
        c.GetOrCreateParam(e.ParamId("h")).Value = 0.7;
        c.GetOrCreateParam(e.ParamId("feather")).Value = 60;
        var cut = Masks.Add(c, MaskShapeKind.Rectangle);                        // a bar cut out of it
        cut.Combine = MaskCombine.Subtract;
        c.GetOrCreateParam(cut.ParamId("h")).Value = 0.08;
        c.GetOrCreateParam(cut.ParamId("w")).Value = 1.2;
        c.GetOrCreateParam(cut.ParamId("rotation")).Value = 20;
        c.GetOrCreateParam(cut.ParamId("feather")).Value = 0;
        AssertClose(await CompareAsync(p, s, 1.0, "mask_picture"), "ellipse minus a bar, cutting the picture");
    }

    [Fact]
    public async Task MaskTheEffects_BlurOnlyInside_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var blur = Effects.Add(c, Effects.Blur);
        c.Params[blur.ParamId("amount")].Value = 16;
        c.MaskTarget = MaskTarget.Effects;
        var e = Masks.Add(c, MaskShapeKind.Ellipse);                            // "blur a face"
        c.GetOrCreateParam(e.ParamId("x")).Value = 0.35;
        c.GetOrCreateParam(e.ParamId("w")).Value = 0.3;
        c.GetOrCreateParam(e.ParamId("h")).Value = 0.45;
        c.GetOrCreateParam(e.ParamId("feather")).Value = 30;
        AssertClose(await CompareAsync(p, s, 1.0, "mask_effects"), "blur only inside an ellipse", rawLimit: 3.3, farOffLimit: 0.03);
    }

    [Fact]
    public async Task MovingFreehandMask_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var star = Masks.Add(c, MaskShapeKind.Polygon);
        star.Points = Enumerable.Range(0, 10).Select(i =>
        {
            double a = i * Math.PI / 5 - Math.PI / 2, r = i % 2 == 0 ? 0.5 : 0.22;
            return new MaskPoint(Math.Cos(a) * r, Math.Sin(a) * r);
        }).ToList();
        c.GetOrCreateParam(star.ParamId("feather")).Value = 8;
        var x = c.GetOrCreateParam(star.ParamId("x"));
        x.SetKeyframe(0, 0.25, Interpolation.Linear);
        x.SetKeyframe(Sec(3), 0.75, Interpolation.Linear);
        foreach (var t in new[] { 0.7, 2.2 })
            AssertClose(await CompareAsync(p, s, t, $"mask_star_{t}"), $"moving star mask at {t} s");
    }

    public static TheoryData<string, double> GradingControls => new()
    {
        { ParamIds.Exposure, 0.4 }, { ParamIds.Contrast, 1.3 }, { ParamIds.Saturation, 0.6 },
        { ParamIds.Temperature, 25 }, { ParamIds.Tint, -15 },
    };

    [Theory, MemberData(nameof(GradingControls))]
    public async Task EachColourControl_MatchesExport(string param, double value)
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(1280, 720, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.GetOrCreateParam(param).Value = value;
        AssertClose(await CompareAsync(p, s, 1.0, "grade_" + param), $"{param} = {value}");
    }

    [Fact]
    public async Task AllColourControlsTogether_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(1280, 720, fx.Cfr60);
        var c = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        c.GetOrCreateParam(ParamIds.Exposure).Value = 0.4;
        c.GetOrCreateParam(ParamIds.Contrast).Value = 1.3;
        c.GetOrCreateParam(ParamIds.Saturation).Value = 0.6;
        c.GetOrCreateParam(ParamIds.Temperature).Value = 25;
        c.GetOrCreateParam(ParamIds.Tint).Value = -15;
        AssertClose(await CompareAsync(p, s, 1.0, "grade_all"), "all colour controls");
    }

    [Fact]
    public async Task OpacityOverSolid_AndAlphaMedia_MatchExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(320, 240, fx.Alpha);
        var top = EditOps.AddTrack(s, TrackKind.Video);
        var solid = EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.SolidColor, SolidColor = "#2040C0", Name = "blue", Duration = Sec(2) });
        var a = EditOps.PlaceMedia(p, s, m[0], 0, top, null).Single();        // ProRes 4444, green at 50 % alpha
        a.GetOrCreateParam(ParamIds.Opacity).Value = 70;
        AssertClose(await CompareAsync(p, s, 0.5, "alpha"), "alpha media at 70 % over a solid");
        Assert.NotNull(solid);
    }

    [Fact]
    public async Task Crossfade_Midpoint_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(320, 180, fx.Red, fx.Blue);
        var red = EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null).Single();
        var blue = EditOps.PlaceMedia(p, s, m[1], Sec(2), s.V1(), null).Single();   // red is 3 s: 1 s overlap
        Assert.True(red.End > blue.Start);
        AssertClose(await CompareAsync(p, s, 2.5, "crossfade"), "crossfade midpoint");
    }

    [Fact]
    public async Task RotationMetadata_IsHonoured_LikeTheExporter()
    {
        if (!Ready()) return;
        // A phone-style file: stored landscape red|blue, tagged "display rotated 90°".
        string rotated = Path.Combine(fx.Dir, "phone_rotated.mp4");
        if (!File.Exists(rotated))
        {
            var r = await fx.Tools!.RunFfmpegAsync(["-v", "error", "-display_rotation:v:0", "-90", "-i", fx.WideRedBlue, "-c", "copy", rotated], default);
            Assert.True(r.ExitCode == 0, r.StdErr);
        }
        var (p, s, m) = await ProjectAsync(180, 320, rotated);
        Assert.NotEqual(0, m[0].Rotation);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        AssertClose(await CompareAsync(p, s, 1.0, "rotmeta"), $"rotation metadata ({m[0].Rotation}°)");
    }

    [Fact]
    public async Task Titles_WithoutATitleSource_AreReported()
    {
        if (!Ready()) return;
        var (p, s, _) = await ProjectAsync(320, 180);
        EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.Title, Name = "Hello", Title = new TitleSettings { Text = "Hello" }, Duration = Sec(2) });
        var gpu = _compositor!.Render(p, s, Sec(1), 320, 180, FrameAt);
        Assert.Contains(gpu.NotOnGpu, x => x.Contains("Hello"));
    }

    private static Clip AddTitle(Sequence s, Track track, TitleSettings t, double startSec = 0, double durSec = 3) =>
        EditOps.AddClip(s, track, new Clip { Kind = ClipKind.Title, Name = t.Text, Title = t, Start = Sec(startSec), Duration = Sec(durSec) });

    [Fact]
    public async Task CentredTitleWithShadow_OverVideo_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        var top = EditOps.AddTrack(s, TrackKind.Video);
        AddTitle(s, top, new TitleSettings { Text = "NORTHERN FRONTIER", FontSize = 96, Bold = true, Shadow = true });
        // Raw allowance for text over video: the exporter blends glyph edges in 4:2:0 (half-res colour), the GPU in RGB,
        // so white edges over saturated colours differ per pixel. Same font, place and shadow (checked side by side).
        AssertClose(await CompareAsync(p, s, 1.5, "title_centred"), "centred title with shadow over video", rawLimit: 3.5);
    }

    [Fact]
    public async Task LowerThirdWithBoxAndOutline_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, _) = await ProjectAsync(640, 360);
        EditOps.AddClip(s, s.V1(), new Clip { Kind = ClipKind.SolidColor, SolidColor = "#304060", Name = "bg", Duration = Sec(3) });
        var top = EditOps.AddTrack(s, TrackKind.Video);
        AddTitle(s, top, new TitleSettings
        {
            Text = "Nerah · lore keeper", FontSize = 54, Color = "#FFD040", OutlineWidth = 3, OutlineColor = "#202020",
            VerticalAnchor = 0.85, BackgroundColor = "#000000AA", Shadow = false,
        });
        AssertClose(await CompareAsync(p, s, 1.0, "title_lower_third"), "lower third with box and outline");
    }

    [Fact]
    public async Task TransformedTitle_MidFade_MatchesExport()
    {
        if (!Ready()) return;
        var (p, s, m) = await ProjectAsync(640, 360, fx.Cfr60);
        EditOps.PlaceMedia(p, s, m[0], 0, s.V1(), null);
        var top = EditOps.AddTrack(s, TrackKind.Video);
        var t = AddTitle(s, top, new TitleSettings { Text = "COMING SOON", FontSize = 120 }, startSec: 1, durSec: 3);
        EditOps.SetFadeIn(t, Sec(1));
        t.GetOrCreateParam(ParamIds.PositionY).Value = -120;
        t.GetOrCreateParam(ParamIds.Scale).Value = 80;
        AssertClose(await CompareAsync(p, s, 1.5, "title_transformed"), "moved, scaled title halfway through its fade", rawLimit: 3.5);
    }

    public void Dispose()
    {
        foreach (var d in _decoders.Values) d.Dispose();
    }
}
