using BadCut.Core.Model;
using BadCut.Export;
using BadCut.Media;
using BadCut.Timeline;
using static BadCut.Tests.TestUtil;

namespace BadCut.Tests;

/// <summary>Custom export settings: your own templates, and the advanced options reaching FFmpeg for real.</summary>
[Collection("media")]
public class CustomExportTests(MediaFixture fx)
{
    [Fact]
    public void Templates_SaveLoadReplaceDelete_NeverOverwriteABuiltIn()
    {
        using var dir = new TempDir();
        var store = new UserPresetStore(Path.Combine(dir.Path, "sub", "export-presets.json"));
        Assert.Empty(store.Load());
        var p = ExportPresets.Get("YouTube 1080p");
        p.TwoPass = true; p.MaxBitrateKbps = 20000; p.Preset = "slower"; p.PixelFormat = "yuv420p10le"; p.SampleRate = 44100; p.AudioChannels = 1;
        p.RateControl = RateControl.Bitrate;
        Assert.Equal("My YouTube", store.Save(p, "  My YouTube "));
        Assert.Equal("YouTube 1080p (mine)", store.Save(p, "YouTube 1080p"));
        var loaded = store.Load().Single(x => x.Name == "My YouTube");
        Assert.True(loaded.TwoPass);
        Assert.Equal((20000, "slower", "yuv420p10le", 44100, 1, RateControl.Bitrate),
            (loaded.MaxBitrateKbps, loaded.Preset, loaded.PixelFormat, loaded.SampleRate, loaded.AudioChannels, loaded.RateControl));
        p.Quality = 30;
        store.Save(p, "My YouTube");                                                     // replace, not duplicate
        Assert.Equal(2, store.Load().Count);
        Assert.Equal(30, store.Load().Single(x => x.Name == "My YouTube").Quality);
        Assert.True(store.Delete("My YouTube"));
        Assert.Equal("YouTube 1080p (mine)", Assert.Single(store.Load()).Name);
        Assert.Equal(19, ExportPresets.Get("YouTube 1080p").Quality);                     // built-in untouched
    }

    [Fact]
    public void DamagedTemplateFile_IsIgnored()
    {
        using var dir = new TempDir();
        string path = Path.Combine(dir.Path, "export-presets.json");
        File.WriteAllText(path, "{ not json");
        Assert.Empty(new UserPresetStore(path).Load());
    }

    private static ExportPlan Plan(ExportProfile prof, string encoder)
    {
        var p = Project.CreateDefault();
        var enc = new EncoderInfo(encoder, prof.VideoCodec, encoder.Contains('_'), "test");
        return FilterGraphBuilder.Build(p, p.ActiveSequence, prof, enc, 0, Sec(2), Path.GetTempPath());
    }

    [Fact]
    public void AdvancedSettings_ReachTheEncoderArguments()
    {
        var prof = ExportPresets.Get("YouTube 1080p");
        prof.RateControl = RateControl.Bitrate; prof.VideoBitrateKbps = 8000; prof.MaxBitrateKbps = 16000;
        prof.TwoPass = true; prof.Preset = "veryslow"; prof.KeyframeIntervalSeconds = 1; prof.PixelFormat = "yuv420p10le";
        var x264 = Plan(prof, "libx264");
        string a = string.Join(" ", x264.OutputArgs);
        Assert.True(x264.TwoPass);
        Assert.Contains("-preset veryslow", a);
        Assert.Contains("-b:v 8000k -maxrate 16000k -bufsize 32000k", a);
        Assert.Contains("-pass %PASS% -passlogfile badcut_pass", a);
        Assert.Contains("-g 60", a);                                                      // 1 s at 60 fps
        Assert.Contains("-pix_fmt yuv420p10le", a);

        var nvenc = Plan(prof, "h264_nvenc");
        string n = string.Join(" ", nvenc.OutputArgs);
        Assert.False(nvenc.TwoPass);
        Assert.Contains("-preset p7", n);
        Assert.Contains("-multipass fullres", n);
        Assert.Contains("-pix_fmt yuv420p", n);                                           // NVENC H.264 is 8-bit only…
        Assert.Contains(nvenc.Warnings, w => w.Contains("8-bit"));                        // …and says so
        prof.VideoCodec = VideoCodecFamily.Hevc;
        Assert.Contains("-pix_fmt p010le", string.Join(" ", Plan(prof, "hevc_nvenc").OutputArgs));

        prof.RateControl = RateControl.Quality;                                           // two-pass only with a bitrate
        Assert.False(Plan(prof, "libx265").TwoPass);
    }

    private async Task<(ExportResult R, MediaAsset M)> ExportAsync(ExportProfile prof, string name, double seconds = 4)
    {
        var p = Project.CreateDefault("Custom export test");
        p.Settings.Width = 640; p.Settings.Height = 360;
        p.Media.Add(await MediaProbe.ProbeAsync(fx.Tools!, fx.Cfr60));
        EditOps.PlaceMedia(p, p.ActiveSequence, p.Media[0], 0, p.ActiveSequence.V1(), p.ActiveSequence.A1());
        prof.Width = 640; prof.Height = 360; prof.PreferHardware = false;
        string outPath = Path.Combine(fx.Dir, "out", name + prof.Extension);
        var job = new ExportJob(p, p.ActiveSequenceId, prof, outPath, 0, Sec(seconds)) { AllowOverwrite = true };
        var r = await ExportRunner.RunAsync(fx.Tools!, job, null, CancellationToken.None, Path.Combine(fx.Dir, "logs"));
        Assert.True(r.Success, r.Error);
        return (r, await MediaProbe.ProbeAsync(fx.Tools!, r.OutputPath!));
    }

    [Fact]
    public async Task TwoPass_TargetSize_LandsClose()
    {
        if (fx.Tools == null) return;
        var prof = ExportPresets.Get("Discord (10 MB)");
        prof.TargetSizeMB = 1.5; prof.TwoPass = true; prof.Preset = "veryfast";
        var (r, _) = await ExportAsync(prof, "two_pass_target");
        double mb = new FileInfo(r.OutputPath!).Length / 1024.0 / 1024.0;
        Console.WriteLine($"[two-pass] target 1.50 MB, got {mb:0.000} MB with {r.EncoderDescription}");
        Assert.Contains("two-pass", r.EncoderDescription);
        Assert.InRange(mb, 1.5 * 0.85, 1.5 * 1.05);                                       // never over, and not far under
    }

    [Fact]
    public async Task TenBitHevc_AndMono44k_AreWhatComesOut()
    {
        if (fx.Tools == null) return;
        var prof = ExportPresets.Get("YouTube 1080p");
        prof.VideoCodec = VideoCodecFamily.Hevc; prof.PixelFormat = "yuv420p10le"; prof.Preset = "ultrafast";
        prof.SampleRate = 44100; prof.AudioChannels = 1;
        var (_, m) = await ExportAsync(prof, "tenbit_mono", seconds: 2);
        Assert.Equal("hevc", m.VideoCodec);
        Assert.Equal("yuv420p10le", m.PixelFormat);
        Assert.Equal(44100, m.SampleRate);
        Assert.Equal(1, m.AudioChannels);
    }
}
